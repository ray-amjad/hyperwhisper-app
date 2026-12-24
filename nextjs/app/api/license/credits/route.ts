import { NextRequest, NextResponse } from "next/server";

import {
  validateCreditDeductionAmount,
  validateIdempotencyKey,
} from "./validation";

import {
  deductCreditBalance,
  deductCreditBalanceOnce,
  findAccountByKey,
  getCreditBalance,
} from "@/src/lib/db-layer";
import { isLookupableLicenseKey } from "@/src/lib/license-key-input";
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
 * - POST: Deduct credits (record usage)
 *
 * SECURITY:
 * - The license key itself acts as authentication
 * - Only valid license keys can query/deduct credits
 * - GET answers "is this key real, and what is it worth" to anyone, so it is
 *   rate limited per IP before any DB lookup (`licenseCreditsRateLimiter`,
 *   300/min on its own budget, #2010). POST is not limited here;
 *   making it cloud-only is #2021.
 */

/**
 * GET /api/license/credits
 *
 * Get credit balance for a license key.
 */
export async function GET(req: NextRequest) {
  const limited = await rateLimitGate(
    licenseCreditsRateLimiter,
    getClientIPFromHeaders(req.headers),
    "GET /api/license/credits",
  );

  if (limited) return limited;

  const { searchParams } = new URL(req.url);
  // Trimmed before the required check, so a blank key is never looked up (#2319).
  const licenseKey = searchParams.get("license_key")?.trim();

  if (!licenseKey) {
    // Same wire-format event as activate (#1299): pathname and type only.
    console.warn("Credits balance: license_key missing", {
      path: req.nextUrl.pathname,
      licenseKeyType: searchParams.has("license_key") ? "string" : "undefined",
    });

    return NextResponse.json(
      { error: "license_key is required" },
      { status: 400 }
    );
  }

  // A NUL byte would make Postgres throw and land in the 500 below (#2079).
  // No stored key has one, so it is answered exactly as an unknown key: the
  // cloud's `isLicenseRefusal` reads this text as "a key we will not charge".
  if (!isLookupableLicenseKey(licenseKey)) {
    return NextResponse.json(
      { error: "License key not found" },
      { status: 400 }
    );
  }

  try {
    const license = await findAccountByKey(licenseKey);

    if (!license) {
      return NextResponse.json(
        { error: "License key not found" },
        { status: 400 }
      );
    }

    if (license.status !== "granted") {
      return NextResponse.json(
        { error: `License is ${license.status}` },
        { status: 400 }
      );
    }

    const credits = await getCreditBalance(license.userId);
    // Opaque and per user, never the user id (#2026). Omitted when unset.
    const creditPoolId = creditPoolIdFor(license.userId);

    return NextResponse.json({
      credits,
      stripe_customer_id: license.stripeCustomerId,
      ...(creditPoolId ? { credit_pool_id: creditPoolId } : {}),
    });
  } catch (error) {
    console.error("Credits balance error:", describeDbError(error));

    return NextResponse.json(
      { error: "Failed to get credit balance" },
      { status: 500 }
    );
  }
}

/** A licence key, an amount and a small metadata object; 16 KB is far above any real request (#3039). */
const MAX_BODY_BYTES = 16 * 1024;

/**
 * POST /api/license/credits
 *
 * Deduct credits from a license (record usage).
 *
 * `idempotency_key` (optional, #3086) makes the charge safe to send again: a
 * repeated key deducts nothing and gets the first charge's numbers back, marked
 * with an `Idempotency-Replayed: true` header, and a key reused with another
 * amount or license is refused with 409. Without a key every request is a new
 * charge.
 *
 * This route is open to any holder of the license key (#2021), so a key must be
 * unguessable: whoever can predict it can claim it first, for a smaller amount,
 * and the real charge then gets the 409.
 */
export async function POST(req: NextRequest) {
  let body: unknown;

  try {
    const text = await readBoundedText(req, MAX_BODY_BYTES);

    if (text instanceof NextResponse) return text;
    body = JSON.parse(text);
  } catch (err) {
    console.error(
      "Credits deduction: request JSON did not parse",
      unparseableRequestFields(req, err),
    );

    return NextResponse.json(
      { error: "Invalid request body" },
      { status: 400 },
    );
  }

  try {
    const {
      license_key: rawLicenseKey,
      amount,
      metadata,
      idempotency_key: idempotencyKey,
    } = isRecord(body) ? body : {};
    // Trimmed before the required check, so a blank key is never looked up (#2319).
    const license_key =
      typeof rawLicenseKey === "string" ? rawLicenseKey.trim() : undefined;

    if (!license_key) {
      // Same wire-format event as activate (#1299): pathname and type only.
      console.warn("Credits deduction: license_key missing", {
        path: req.nextUrl.pathname,
        licenseKeyType: isRecord(body)
          ? typeof rawLicenseKey
          : "no-body-object",
      });

      return NextResponse.json(
        { error: "license_key is required" },
        { status: 400 }
      );
    }

    const amountError = validateCreditDeductionAmount(amount);

    if (amountError) {
      return NextResponse.json({ error: amountError }, { status: 400 });
    }

    // The validator proves this branch. Keep the local check so TypeScript also
    // narrows the untrusted JSON value.
    if (typeof amount !== "number") {
      return NextResponse.json(
        { error: "amount must be a finite positive number" },
        { status: 400 }
      );
    }

    const idempotencyKeyError = validateIdempotencyKey(idempotencyKey);

    if (idempotencyKeyError) {
      return NextResponse.json({ error: idempotencyKeyError }, { status: 400 });
    }

    // A NUL byte would make Postgres throw and land in the 500 below (#2079).
    // Answered as an unknown key, as the GET above explains.
    if (!isLookupableLicenseKey(license_key)) {
      return NextResponse.json(
        { error: "License key not found" },
        { status: 400 }
      );
    }

    const license = await findAccountByKey(license_key);

    if (!license) {
      return NextResponse.json(
        { error: "License key not found" },
        { status: 400 }
      );
    }

    if (license.status !== "granted") {
      return NextResponse.json(
        { error: `License is ${license.status}` },
        { status: 400 }
      );
    }

    let newCredits: number;
    let replayed = false;

    try {
      // Atomic SQL decrement (floored at 0) — concurrent POSTs cannot
      // double-spend via a read-then-write race.
      if (typeof idempotencyKey === "string") {
        const result = await deductCreditBalanceOnce({
          idempotencyKey,
          accountKeyId: license.id,
          userId: license.userId,
          amount,
        });

        if (result.status === "conflict") {
          console.warn("Credits deduction: idempotency_key reused for a different charge", {
            path: req.nextUrl.pathname,
            amount,
          });

          return NextResponse.json(
            { error: "idempotency_key was already used for a different charge" },
            { status: 409 }
          );
        }

        newCredits = result.balance;
        replayed = result.status === "replayed";
      } else {
        newCredits = await deductCreditBalance(license.userId, amount);
      }
    } catch (updateError) {
      console.error("Credit deduction failed:", describeDbError(updateError));
      return NextResponse.json(
        { error: "Failed to deduct credits. Please retry." },
        { status: 409 }
      );
    }

    console.log(`Credits ${replayed ? "deduction replayed" : "deducted"}: ${amount} from license ${license_key.substring(0, 7)}...`, {
      remaining: newCredits,
      metadata,
    });

    // The cloud rewrites its licence cache from this reply, so it carries the
    // pool id too: a key cached without one (or under a rotated secret) gets
    // the current one at its next charge, not only when its cache expires
    // (#2026). Omitted when unset.
    const creditPoolId = creditPoolIdFor(license.userId);

    return NextResponse.json(
      {
        credits_remaining: newCredits,
        credits_deducted: amount,
        ...(creditPoolId ? { credit_pool_id: creditPoolId } : {}),
      },
      // A replayed balance is as old as the first charge. The header says so.
      replayed ? { headers: { "Idempotency-Replayed": "true" } } : undefined,
    );
  } catch (error) {
    console.error("Credits deduction error:", describeDbError(error));

    return NextResponse.json(
      { error: "Failed to deduct credits" },
      { status: 500 }
    );
  }
}
