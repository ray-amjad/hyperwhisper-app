import { key } from "../input";

import { settlementHeaders, settlementRef } from "./settlement";
import { logCallerCheck } from "./caller-check";
import { validateCreditDeductionAmount } from "./validation";

import {
  deductCreditBalance,
  findAccountById,
  findAccountByKey,
  getCreditBalance,
} from "@/src/lib/db-layer";
import { timingSafeEqualSecret } from "@/lib/security/timing-safe-secret";
import { USE_D1 } from "@/src/db/backend";
import { findCreditReceipt } from "@/src/lib/d1/ledger";
import { isLookupableLicenseKey } from "@/src/lib/license-key-input";
import { licenseErrorCode, licenseErrorDocs } from "@/src/lib/license-error-code";
import { isRecord } from "@/src/lib/type-guards";
import { readBoundedText } from "@/src/lib/bounded-body";
import { unparseableRequestFields } from "@/src/lib/unparseable-request-fields";
import { creditPoolIdFor } from "@/src/lib/credit-pool-id";
import { reportRouteFailure } from "@/src/server/http/route-failure";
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
 * - POST: Deduct credits (record usage)
 *
 * SECURITY:
 * - Only valid license keys can query/deduct credits
 * - Charges with an idempotency_key also require the verified Cloud secret.
 * - GET answers "is this key real, and what is it worth" to anyone, so it is
 *   rate limited per IP before any DB lookup (`licenseCreditsRateLimiter`,
 *   300/min on its own budget, #2010). POST is not limited here;
 *   making it cloud-only is #2021.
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
 *
 * A key sent in the header also gets `account_ref`, the id of its row. The
 * apps open `/credits?account=<account_ref>` with it.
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

    return Response.json(
      {
        credits,
        stripe_customer_id: license.stripeCustomerId,
        ...(headerKey ? { account_ref: license.id } : {}),
        ...(creditPoolId ? { credit_pool_id: creditPoolId } : {}),
        ...(license.expiresAt
          ? { expires_at: license.expiresAt.toISOString() }
          : {}),
      },
      { headers: settlementHeaders(req, license) },
    );
  } catch (error) {
    reportRouteFailure(req, "credits", "Credits balance error:", error);

    return creditsError("Failed to get credit balance", 500);
  }
}

/** A licence key, an amount and a small metadata object; 16 KB is far above any real request (#3039). */
const MAX_BODY_BYTES = 16 * 1024;

/**
 * POST /api/license/credits
 *
 * Deduct credits from a license (record usage). On D1 an idempotency_key
 * replays the original amounts for seven days. Changing the amount or
 * account within that window returns 409.
 * Cloud can also settle a rotated key with its signed admission reference.
 */
export async function POST(req: Request) {
  const cloud = logCallerCheck(req);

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
      admitted_key: admittedKey,
      settlement_ref: reference,
      idempotency_key: idempotencyKey,
      amount,
      metadata,
    } = isRecord(body) ? body : {};

    // A retryable Cloud charge deliberately omits license_key. An older
    // Worker cannot accidentally apply either send as an unkeyed deduction.
    const settlement = admittedKey !== undefined || reference !== undefined;
    const secret = cloud ? req.headers.get("x-internal-secret") : null;

    if (
      (settlement || idempotencyKey !== undefined) &&
      (typeof idempotencyKey !== "string" ||
        !/^[A-Za-z0-9._:-]{16,100}$/.test(idempotencyKey))
    ) {
      return creditsError("Invalid idempotency_key", 400);
    }

    const license_key = key.safeParse(
      settlement ? admittedKey : rawLicenseKey,
    ).data;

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

    let license;

    if (settlement) {
      if (
        !secret ||
        rawLicenseKey !== undefined ||
        typeof reference !== "string" ||
        !/^[a-f0-9-]{36}\.[a-f0-9]{64}$/.test(reference)
      ) {
        return creditsError("Invalid settlement reference", 403);
      }
      license = await findAccountById(reference.split(".")[0]);
      if (
        license &&
        !timingSafeEqualSecret(
          reference,
          settlementRef(license, license_key, secret),
        )
      ) {
        return creditsError("Invalid settlement reference", 403);
      }
    } else {
      if (idempotencyKey !== undefined && !cloud) {
        return creditsError("Unauthorized", 403);
      }
      license = await findAccountByKey(license_key);
    }

    if (!license) {
      return creditsError("License key not found", 400);
    }

    const invalid = license.status !== "granted";
    let result: Awaited<ReturnType<typeof deductCreditBalance>>;

    try {
      if (invalid) {
        // A signed Cloud retry can acknowledge a charge committed before
        // revocation. Never enter the spend path for an invalid key.
        const receipt =
          settlement && USE_D1 && typeof idempotencyKey === "string"
            ? await findCreditReceipt(license.id, amount, idempotencyKey)
            : null;

        if (!receipt) return creditsError(`License is ${license.status}`, 400);
        result = receipt;
      } else {
        result = await deductCreditBalance(
          license.userId,
          amount,
          typeof idempotencyKey === "string"
            ? { accountKeyId: license.id, idempotencyKey }
            : undefined,
        );
      }
    } catch (updateError) {
      reportRouteFailure(
        req,
        "credits",
        "Credit deduction failed:",
        updateError,
      );

      return creditsError("Failed to deduct credits. Please retry.", 409);
    }

    if (result.status === "conflict") {
      return creditsError(
        "idempotency_key was already used for a different charge",
        409,
      );
    }

    const replayed = result.status === "replayed";
    // Cloud already reads this header as "do not admit the old key again".
    const invalidateKey =
      invalid || (settlement && license.key !== license_key);
    const headers: Record<string, string> = invalidateKey
      ? { "X-Credit-Key-Rotated": "true" }
      : cloud
        ? settlementHeaders(req, license)
        : {};

    if (replayed) headers["Idempotency-Replayed"] = "true";

    console.log(
      `Credits ${replayed ? "replayed" : "deducted"}: ${result.deductedAmount} from license ${license_key.substring(0, 7)}...`,
      {
        remaining: result.balance,
        metadata,
      },
    );

    // The cloud rewrites its licence cache from this reply, so it carries the
    // pool id too: a key cached without one (or under a rotated secret) gets
    // the current one at its next charge, not only when its cache expires
    // (#2026). Omitted when unset.
    const creditPoolId = creditPoolIdFor(license.userId);

    return Response.json(
      {
        credits_remaining: result.balance,
        credits_deducted: result.deductedAmount,
        ...(creditPoolId ? { credit_pool_id: creditPoolId } : {}),
        ...(license.expiresAt
          ? { expires_at: license.expiresAt.toISOString() }
          : {}),
      },
      { headers },
    );
  } catch (error) {
    reportRouteFailure(req, "credits", "Credits deduction error:", error);

    return creditsError("Failed to deduct credits", 500);
  }
}
