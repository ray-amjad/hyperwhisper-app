import { key } from "../input";

import { checkCaller } from "./caller-check";
import { validateCreditDeductionAmount } from "./validation";

import {
  deductCreditBalance,
  findAccountByKey,
  getCreditBalance,
} from "@/src/lib/db-layer";
import { isLookupableLicenseKey } from "@/src/lib/license-key-input";
import { licenseErrorCode, licenseErrorDocs } from "@/src/lib/license-error-code";
import { isRecord } from "@/src/lib/type-guards";
import { readBoundedText } from "@/src/lib/bounded-body";
import { unparseableRequestFields } from "@/src/lib/unparseable-request-fields";
import { creditPoolIdFor } from "@/src/lib/credit-pool-id";
import { describeDbError } from "@/lib/shared/db-error";
import { licenseCreditsRateLimiter } from "@/lib/rate-limit";
import { rateLimitGate } from "@/lib/rate-limit-gate";
import { getClientIPFromHeaders } from "@/server/api/routers/download-ip";

/**
 * License Credits API
 *
 * Manages credit balance for licensed users.
 * Used by HyperWhisper Cloud (CF Workers) to check balance and deduct credits.
 *
 * ENDPOINTS:
 * - GET: Get credit balance for a license key
 * - POST: Deduct credits (record usage), for HyperWhisper Cloud only
 *
 * SECURITY:
 * - The license key itself acts as authentication; POST also needs the right
 *   `x-internal-secret` and answers 401 without it (#2021)
 * - Only valid license keys can query/deduct credits
 * - GET answers "is this key real, and what is it worth" to anyone, so it is
 *   rate limited per IP before any DB lookup (`licenseCreditsRateLimiter`,
 *   300/min on its own budget, #2010). POST is not rate limited.
 */

/** The key in `Authorization: Bearer <key>`; any other scheme, or none, is no key. */
function bearerLicenseKey(req: Request): string | undefined {
  const match = /^Bearer\s+(.*)$/i.exec(
    req.headers.get("authorization")?.trim() ?? "",
  );

  return match?.[1].trim() || undefined;
}

/** The words are fixed (installed apps and the cloud read them); `code` is for programs. */
function creditsError(error: string, status: number): Response {
  const code = licenseErrorCode(error);

  return Response.json(
    { error, code, docs: licenseErrorDocs(code) },
    { status },
  );
}

/**
 * GET /api/license/credits
 *
 * Get credit balance for a license key, sent as `Authorization: Bearer <key>`
 * or, by older callers, as `?license_key=` (#2012: a URL ends up in access
 * logs). The header wins when both are sent.
 */
export async function GET(req: Request) {
  const limited = await rateLimitGate(
    licenseCreditsRateLimiter,
    getClientIPFromHeaders(req.headers),
    "GET /api/license/credits",
  );

  if (limited) return limited;

  const { searchParams } = new URL(req.url);
  const headerKey = bearerLicenseKey(req);
  // Trimmed before the required check, so a blank key is never looked up (#2319).
  const licenseKey = key.safeParse(headerKey ?? searchParams.get("license_key")).data;

  if (licenseKey) {
    // Shows when `?license_key=` can be removed. Never the key itself.
    console.log(
      JSON.stringify({
        event: "license_credits.key_source",
        accountKeySource: headerKey ? "header" : "query",
      }),
    );
  } else {
    // Same wire-format event as activate (#1299): pathname and type only.
    console.warn("Credits balance: license_key missing", {
      path: new URL(req.url).pathname,
      licenseKeyType: searchParams.has("license_key") ? "string" : "undefined",
    });

    return creditsError("license_key is required", 400);
  }

  // A NUL byte would make Postgres throw and land in the 500 below (#2079).
  // No stored key has one, so it is answered exactly as an unknown key: the
  // cloud's `isLicenseRefusal` reads this text as "a key we will not charge".
  if (!isLookupableLicenseKey(licenseKey)) {
    return creditsError("License key not found", 400);
  }

  try {
    const license = await findAccountByKey(licenseKey);

    if (!license) {
      return creditsError("License key not found", 400);
    }

    if (license.status !== "granted") {
      return creditsError(`License is ${license.status}`, 400);
    }

    const credits = await getCreditBalance(license.userId);
    // Opaque and per user, never the user id (#2026). Omitted when unset.
    const creditPoolId = creditPoolIdFor(license.userId);

    return Response.json({
      credits,
      stripe_customer_id: license.stripeCustomerId,
      ...(creditPoolId ? { credit_pool_id: creditPoolId } : {}),
      ...(license.expiresAt ? { expires_at: license.expiresAt.toISOString() } : {}),
    });
  } catch (error) {
    console.error("Credits balance error:", describeDbError(error));

    return creditsError("Failed to get credit balance", 500);
  }
}

/** A licence key, an amount and a small metadata object; 16 KB is far above any real request (#3039). */
const MAX_BODY_BYTES = 16 * 1024;

/**
 * POST /api/license/credits
 *
 * Deduct credits from a license (record usage). HyperWhisper Cloud only: any
 * other call is refused before its body is read.
 */
export async function POST(req: Request) {
  if (checkCaller(req) !== "right") {
    return creditsError("Only HyperWhisper Cloud can charge credits", 401);
  }

  let body: unknown;

  try {
    const text = await readBoundedText(req, MAX_BODY_BYTES);

    if (text instanceof Response) return text;
    body = JSON.parse(text);
  } catch (err) {
    console.error(
      "Credits deduction: request JSON did not parse",
      unparseableRequestFields(req, err),
    );

    return creditsError("Invalid request body", 400);
  }

  try {
    const {
      license_key: rawLicenseKey,
      amount,
      metadata,
    } = isRecord(body) ? body : {};
    // Trimmed before the required check, so a blank key is never looked up (#2319).
    const license_key =
      key.safeParse(rawLicenseKey).data;

    if (!license_key) {
      // Same wire-format event as activate (#1299): pathname and type only.
      console.warn("Credits deduction: license_key missing", {
        path: new URL(req.url).pathname,
        licenseKeyType: isRecord(body)
          ? typeof rawLicenseKey
          : "no-body-object",
      });

      return creditsError("license_key is required", 400);
    }

    const amountError = validateCreditDeductionAmount(amount);

    if (amountError) {
      return creditsError(amountError, 400);
    }

    // The validator proves this branch. Keep the local check so TypeScript also
    // narrows the untrusted JSON value.
    if (typeof amount !== "number") {
      return creditsError("amount must be a finite positive number", 400);
    }

    // A NUL byte would make Postgres throw and land in the 500 below (#2079).
    // Answered as an unknown key, as the GET above explains.
    if (!isLookupableLicenseKey(license_key)) {
      return creditsError("License key not found", 400);
    }

    const license = await findAccountByKey(license_key);

    if (!license) {
      return creditsError("License key not found", 400);
    }

    if (license.status !== "granted") {
      return creditsError(`License is ${license.status}`, 400);
    }

    let newCredits: number;

    try {
      // Atomic SQL decrement (floored at 0) — concurrent POSTs cannot
      // double-spend via a read-then-write race.
      newCredits = await deductCreditBalance(license.userId, amount);
    } catch (updateError) {
      console.error("Credit deduction failed:", describeDbError(updateError));
      return creditsError("Failed to deduct credits. Please retry.", 409);
    }

    console.log(`Credits deducted: ${amount} from license ${license_key.substring(0, 7)}...`, {
      remaining: newCredits,
      metadata,
    });

    // The cloud rewrites its licence cache from this reply, so it carries the
    // pool id too: a key cached without one (or under a rotated secret) gets
    // the current one at its next charge, not only when its cache expires
    // (#2026). Omitted when unset.
    const creditPoolId = creditPoolIdFor(license.userId);

    return Response.json({
      credits_remaining: newCredits,
      credits_deducted: amount,
      ...(creditPoolId ? { credit_pool_id: creditPoolId } : {}),
      ...(license.expiresAt ? { expires_at: license.expiresAt.toISOString() } : {}),
    });
  } catch (error) {
    console.error("Credits deduction error:", describeDbError(error));

    return creditsError("Failed to deduct credits", 500);
  }
}
