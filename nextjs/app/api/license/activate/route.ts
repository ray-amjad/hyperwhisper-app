import { NextRequest, NextResponse } from "next/server";

import { readBoundedText } from "@/src/lib/bounded-body";
import { unparseableRequestFields } from "@/src/lib/unparseable-request-fields";
import {
  checkLicenseKey,
  invalidLicenseResponse,
} from "@/src/lib/license-validation";
import { licenseValidateRateLimiter } from "@/lib/rate-limit";
import { countFailOpen } from "@/lib/rate-limit-gate";
import { getClientIPFromHeaders } from "@/server/api/routers/download-ip";
import { describeDbError } from "@/lib/shared/db-error";

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null;
}

/** The only field read is a licence key; 16 KB is far above any real request (#3039). */
const MAX_BODY_BYTES = 16 * 1024;

/**
 * License Activation API (legacy compatibility)
 *
 * This endpoint exists for backwards compatibility only.
 * Device tracking has moved to the /validate endpoint.
 *
 * BACKWARDS COMPATIBILITY:
 * - Old macOS app versions still call this endpoint and treat the
 *   response as the authoritative "is this license valid?" check
 * - Performs a REAL license check (DB lookup + status check) so
 *   invalid keys fail closed instead of open
 * - Returns a dummy activation_id on success - old apps expect it,
 *   but it is never used (deactivate is a stub)
 *
 * NEW FLOW:
 * - New app versions just call /validate with device_id
 * - No activation/deactivation - fair usage policy instead
 *
 * INVALID REPLIES CARRY A `reason` (LicenseInvalidReason):
 * This endpoint is backed by the same `checkLicenseKey` as /validate, so its
 * rejections carry the same machine-readable `reason` and are serialized by the
 * same `invalidLicenseResponse`. Keep it that way — one function behind two
 * endpoints that answer differently is how the wire contract drifts. What the
 * field means is documented once on `LicenseInvalidReason` in
 * src/lib/license-validation-probe.ts.
 */
export async function POST(req: NextRequest) {
  // Rate limit by IP before any DB lookup. Like /validate, this endpoint is
  // unauthenticated, so it shares the same limiter.
  const clientIP = getClientIPFromHeaders(req.headers);
  // Fails open (`countFailOpen`): a rate-limiter failure must not turn every
  // licence check into a bare 500 with no `reason` (#2058).
  const rateLimit = await countFailOpen(
    () => licenseValidateRateLimiter.limit(clientIP),
    "license activate",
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

    if (text instanceof NextResponse) return text;
    body = JSON.parse(text);
  } catch (err) {
    console.error(
      "License activate: request JSON did not parse",
      unparseableRequestFields(req, err),
    );
    return invalidLicenseResponse({
      valid: false,
      error: "Invalid request body",
      status: 400,
      reason: "bad_request",
    });
  }

  const license_key =
    isRecord(body) && typeof body.license_key === "string"
      ? body.license_key.trim()
      : undefined;

  if (!license_key) {
    // A client and this route disagree about the wire format (#1299). The
    // body may still carry the key under another name, so log only the
    // pathname and the TYPE of `license_key`, never a body value.
    console.warn("License activate: license key missing", {
      path: req.nextUrl.pathname,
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
    const result = await checkLicenseKey(license_key);

    if (!result.valid) {
      return invalidLicenseResponse(result);
    }

    // Old apps expect an activation_id, so we generate a UUID
    // This ID is never used - deactivate is also a stub
    return NextResponse.json({
      valid: true,
      activation_id: crypto.randomUUID(),
    });
  } catch (error) {
    console.error("License activation error:", describeDbError(error));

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
