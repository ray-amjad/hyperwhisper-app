import { settlementHeaders } from "../credits/settlement";
import { validation } from "../input";

import { readBoundedText } from "@/src/lib/bounded-body";
import { unparseableRequestFields } from "@/src/lib/unparseable-request-fields";
import {
  upsertDeviceValidation,
  getCreditBalance,
  type AccountKeyRow,
} from "@/src/lib/db-layer";
import {
  checkLicenseKey,
  invalidLicenseResponse,
  probeLicenseKey,
} from "@/src/lib/license-validation";
import {
  licenseValidateCloudRateLimiter,
  licenseValidateRateLimiter,
} from "@/lib/rate-limit";
import { countFailOpen } from "@/lib/rate-limit-gate";
import { timingSafeEqualSecret } from "@/lib/security/timing-safe-secret";
import { getClientIPFromHeaders } from "@/server/api/routers/download-ip";
import { reportRouteFailure } from "@/src/server/http/route-failure";
import { env } from "@/src/env/server.mjs";
import { creditPoolIdFor } from "@/src/lib/credit-pool-id";
import { isStorableText } from "@/src/lib/license-key-input";

const MAX_DEVICE_NAME_LENGTH = 255;

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null;
}

/**
 * The device fields as the database can store them. Postgres refuses a NUL
 * byte in a text parameter (#2688), which failed the whole device write:
 * - a `device_id` with NUL is malformed, so the device is not tracked (a
 *   warning says so; stripping could merge two ids into one row);
 * - a `device_name` with NUL has each NUL replaced by a space (then trimmed),
 *   so the name is kept (dropping it would make the upsert overwrite a stored
 *   name with null) and "Studio\0Mac" stays two words. A name that is only
 *   NULs and spaces ends up empty and is handled like an empty name today.
 * Called only once the key is valid, so a rejected key logs no warning.
 */
function deviceFields(payload: Record<string, unknown>): {
  deviceId?: string;
  deviceName?: string;
} {
  let deviceId =
    typeof payload.device_id === "string" ? payload.device_id : undefined;

  if (deviceId !== undefined && !isStorableText(deviceId)) {
    console.warn(
      "License validate: device_id contains NUL, device not tracked",
    );
    deviceId = undefined;
  }

  let deviceName =
    typeof payload.device_name === "string" ? payload.device_name : undefined;

  if (deviceName !== undefined && !isStorableText(deviceName)) {
    deviceName = deviceName.replaceAll("\0", " ").trim();
  }

  if (deviceName && deviceName.length > MAX_DEVICE_NAME_LENGTH) {
    // Count code points so truncation never splits a surrogate pair.
    deviceName = Array.from(deviceName)
      .slice(0, MAX_DEVICE_NAME_LENGTH)
      .join("");
  }

  return { deviceId, deviceName };
}

/**
 * License Validation API
 *
 * Validates license keys against the database.
 * The database holds both Stripe-issued licenses and imported legacy
 * (Polar-era) licenses; it is the single source of truth.
 *
 * DEVICE TRACKING:
 * When device_id is provided, tracks the device validation in the
 * device_validations table for fair usage policy monitoring.
 *
 * BACKWARD COMPATIBILITY:
 * - macOS app calls this endpoint with same request/response format
 * - device_id is optional - old apps without it still work
 *
 * EXTENDED RESPONSE (when include_credits=true):
 * - Returns credit balance for CF Workers to cache
 * - Used by HyperWhisper Cloud for usage-based billing
 * - `credit_pool_id` (#2026): an opaque HMAC of the owning user, the same for
 *   every key that user holds, so the cloud counts their credit holds against
 *   one balance. Absent when CREDIT_POOL_ID_SECRET is unset; the raw user id
 *   never leaves the site.
 * - `matched_upper_case`: only when the key was typed in lower case (#2938) and
 *   the stored key is its upper-case form. The cloud caches, holds credits and
 *   charges under the stored one, so two spellings are never two accounts.
 * - `expires_at`: only on a temporary test key, so the cloud caches it no longer
 *   than it lives. The credits replies carry it too; the cloud rewrites its
 *   cache from those.
 *
 * CHECKS:
 * 1. License key exists in database
 * 2. Status is "granted" (not revoked/disabled)
 * (Lookup + status check live in src/lib/license-validation.ts, shared with
 * the legacy /activate endpoint.)
 *
 * INVALID REPLIES CARRY A `reason` (LicenseInvalidReason):
 * EVERY `{ valid: false }` body from this route — including the 429 rate-limit
 * reply and the 500 catch-all — carries a machine-readable `reason`. There is
 * no invalid exit without one: they are all serialized by
 * `invalidLicenseResponse`, which takes a `LicenseInvalid` and so cannot omit
 * the field. The macOS app relies on that invariant, treating a MISSING reason
 * as "report it" — see `licenseVerdictReason` in
 * app/macos/hyperwhisper/Managers/LicenseNetworkService.swift.
 *
 * Why the field exists at all, and what each value means, is documented once on
 * `LicenseInvalidReason` in src/lib/license-validation-probe.ts. Don't restate
 * it here.
 *
 * Purely additive: `valid`, `error` and the status codes are unchanged, and
 * existing readers that ignore the field are unaffected.
 */

/**
 * Tracks device validation for fair usage monitoring.
 * This is non-blocking - errors are logged but don't fail the validation.
 */
async function trackDeviceValidation(
  req: Request,
  license: AccountKeyRow,
  deviceId: string,
  deviceName?: string,
): Promise<void> {
  try {
    await upsertDeviceValidation(license, deviceId, deviceName);
  } catch (error) {
    // Log but don't fail validation - tracking is non-critical
    reportRouteFailure(req, "validate", "Device tracking error:", error);
  }
}

/** A licence key plus a device id and name; 16 KB is far above any real request (#3039). */
const MAX_BODY_BYTES = 16 * 1024;

export async function POST(req: Request) {
  // Rate limit by IP before any DB lookup, capping what an unauthenticated
  // caller can drive.
  const clientIP = getClientIPFromHeaders(req.headers);
  // HyperWhisper Cloud's own lookups count on their own allowance. A missing or
  // wrong secret is not refused: it is a public call, on the public allowance.
  const limiter = timingSafeEqualSecret(
    req.headers.get("x-internal-secret"),
    env.HYPERWHISPER_INTERNAL_SECRET,
  )
    ? licenseValidateCloudRateLimiter
    : licenseValidateRateLimiter;
  // Fails open (`countFailOpen`): a rate-limiter failure must not turn every
  // licence check into a bare 500 with no `reason` (#2058).
  const rateLimit = await countFailOpen(
    () => limiter.limit(clientIP),
    "license validate",
  );

  if (rateLimit.limited) {
    // `lookup_failed`, not `bad_request`: the request was well-formed, we
    // simply declined to establish the license's state. Never a verdict.
    return invalidLicenseResponse(
      {
        valid: false,
        error: "Too many requests. Please try again later.",
        status: 429,
        reason: "lookup_failed",
      },
      { "Retry-After": String(rateLimit.retryAfterSeconds) },
    );
  }

  let body: unknown;
  try {
    const text = await readBoundedText(req, MAX_BODY_BYTES);

    if (text instanceof Response) return text;
    body = JSON.parse(text);
  } catch (err) {
    console.error(
      "License validate: request JSON did not parse",
      unparseableRequestFields(req, err),
    );
    return invalidLicenseResponse({
      valid: false,
      error: "Invalid request body",
      status: 400,
      reason: "bad_request",
    });
  }

  const payload = validation.safeParse(body).data;
  const license_key = payload?.license_key;
  const include_credits = payload?.include_credits === true;
  const probe_only = payload?.probe_only === true;

  if (!payload || !license_key) {
    // Same wire-format event as activate (#1299): pathname and type only.
    console.warn("License validate: license key missing", {
      path: new URL(req.url).pathname,
      licenseKeyType: isRecord(body)
        ? typeof body.license_key
        : "no-body-object",
    });

    return invalidLicenseResponse({
      valid: false,
      error: "License key is required",
      status: 400,
      reason: "bad_request",
    });
  }

  try {
    if (probe_only === true) {
      const result = await probeLicenseKey(license_key);
      if (!result.valid) {
        return invalidLicenseResponse(result);
      }
      return Response.json({ valid: true });
    }

    // Lookup in database + status check
    const result = await checkLicenseKey(license_key);

    if (!result.valid) {
      return invalidLicenseResponse(result);
    }

    const license = result.license;

    // DEVICE TRACKING: Record device validation for fair usage monitoring
    const { deviceId, deviceName } = deviceFields(payload);
    if (deviceId) {
      await trackDeviceValidation(req, license, deviceId, deviceName);
    }

    // License is valid - return extended info if requested
    if (include_credits) {
      const credits = await getCreditBalance(license.userId);
      const creditPoolId = creditPoolIdFor(license.userId);

      return Response.json({
        valid: true,
        credits,
        stripe_customer_id: license.stripeCustomerId || null,
        ...(creditPoolId ? { credit_pool_id: creditPoolId } : {}),
        // Found only in upper case (#2938): the cloud goes on with that spelling.
        ...(license.key !== license_key ? { matched_upper_case: true } : {}),
        ...(license.expiresAt ? { expires_at: license.expiresAt.toISOString() } : {}),
      }, { headers: settlementHeaders(req, license) });
    }

    // Basic response for macOS app compatibility
    return Response.json({ valid: true });
  } catch (error) {
    reportRouteFailure(req, "validate", "License validation error:", error);

    // An unexpected fault: we could not establish the license's state, which is
    // exactly `lookup_failed`. Not a verdict — the client must keep reporting it.
    return invalidLicenseResponse({
      valid: false,
      error: "Failed to validate license. Please try again later.",
      status: 500,
      reason: "lookup_failed",
    });
  }
}
