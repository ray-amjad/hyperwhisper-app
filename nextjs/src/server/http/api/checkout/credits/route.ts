import { z } from "zod";

import { stripe } from "@/lib/clients/stripe";
import { stripeCustomerBelongsTo } from "@/lib/services/stripe-customer";
import {
  findAccountById,
  findAccountByKey,
  updateAccountKey,
  type AccountKeyRow,
} from "@/src/lib/db-layer";
import { normalizeEmail } from "@/src/db/dialect";
import { maskAccountKey } from "@/src/lib/account-key-fingerprint";
import { auth } from "@/src/lib/auth";
import { mayTopUpAccountKey } from "@/src/lib/session-sign-in-method";
import { isLookupableLicenseKey } from "@/src/lib/license-key-input";
import { isRecord } from "@/src/lib/type-guards";
import { readBoundedText } from "@/src/lib/bounded-body";
import { unparseableRequestFields } from "@/src/lib/unparseable-request-fields";
import { describeDbError } from "@/lib/shared/db-error";
import { checkoutRateLimiter } from "@/lib/rate-limit";
import { rateLimitGate } from "@/lib/rate-limit-gate";
import { getClientIPFromHeaders } from "@/server/api/routers/download-ip";
import {
  validateCreditPurchaseAmount,
  computeCreditPurchase,
} from "./validation";

/** A licence key, a pack amount and an email; 16 KB is far above any real request (#3039). */
const MAX_BODY_BYTES = 16 * 1024;

/**
 * Stripe Checkout API Route for Credit Purchases
 *
 * Creates a Stripe Checkout Session for HyperWhisper credit purchases. The
 * license key IS the wallet, so this is the only way to obtain a key: a guest
 * can buy credits with no key and the webhook mints + emails one. Topping up an
 * existing key is the other path.
 *
 * REQUEST BODY:
 * - amount: whole dollars, 5..500 (1000 credits per $1)
 * - licenseKey (optional): when present, top up that key instead of minting.
 *   A present key that is not a string (null included) is refused with a 400,
 *   never treated as absent: that would sell the buyer a second wallet (#2081).
 * - accountKeyId (optional): the dashboard's way to name the key to top up,
 *   since it no longer holds the key itself (#2012). Needs a signed-in session
 *   of that key's account (`findSessionKey`). Wins over `licenseKey`.
 * - email (optional): mint path only. Prefills the Stripe checkout email so the
 *   minted key is emailed to that address; ignored when topping up a key.
 * - code (optional): a customer-facing promotion code to resolve with Stripe.
 *
 * PRICING (two non-bundled line items):
 * - Credits: amount * 100 cents -> amount * 1000 credits
 * - Processing fee (6%): round(amount * 100 * 0.06) cents — revenue, never
 *   granted as credits, and non-refundable.
 *
 * STRIPE METADATA (read by the webhook):
 * - purchase_type: "credits"
 * - credit_amount: credits to grant
 * - fee_cents: the processing fee charged
 * - account_key_id: present ONLY when topping up an existing key (absent => mint)
 * - license_key: with it, the start of that key. Never the key: Stripe keeps it.
 *
 * RATE LIMIT: per IP (`checkoutRateLimiter`), before the body is read — every
 * call that gets through creates a Stripe Checkout Session (#2010).
 */

/**
 * The key a signed-in caller asks to top up, or null: no session, not a key of
 * that session's account, or one it may not buy for (`mayTopUpAccountKey`).
 * The three get the same answer.
 */
async function findSessionKey(
  req: Request,
  id: unknown,
): Promise<AccountKeyRow | null> {
  const parsed = z.string().uuid().safeParse(id);

  if (!parsed.success) return null;
  const session = await auth.api.getSession({ headers: req.headers });

  if (!session?.user) return null;
  const license = await findAccountById(parsed.data);

  // The dashboard lists keys by email; both move together on an email change.
  return license &&
    license.userId === session.user.id &&
    normalizeEmail(license.email) === normalizeEmail(session.user.email) &&
    mayTopUpAccountKey(license.id, session.session)
    ? license
    : null;
}

// Stripe can issue the same code to different customers. Only the server's
// resolved customer may use a restricted code. Checkout checks redemption rules.
async function findPromotionId(code: string, customer?: string) {
  const query = { code, active: true, limit: 1 };
  let [promotion] = (await stripe.promotionCodes.list(query)).data;

  if (promotion?.customer && customer && promotion.customer !== customer) {
    [promotion] = (
      await stripe.promotionCodes.list({ ...query, customer })
    ).data;
  }
  if (
    !promotion?.active ||
    promotion.code.toLowerCase() !== code.toLowerCase() ||
    promotion.customer_account ||
    (promotion.customer && promotion.customer !== customer)
  ) {
    return null;
  }

  return promotion.id;
}

const invalidCode = "Check your link. This promotion code can’t be applied.";

const purchase = z.object({
  // Validate amount first, even when both fields are malformed.
  amount: z.unknown().transform((value, ctx) => {
    const error = validateCreditPurchaseAmount(value);
    if (error !== null || typeof value !== "number") {
      ctx.addIssue({ code: "custom", message: error ?? "amount must be a finite number" });
      return z.NEVER;
    }
    return value;
  }),
  accountKeyId: z.unknown().optional(),
  licenseKey: z.unknown().optional(),
  email: z.unknown().optional(),
  code: z.string(invalidCode).trim().min(1, invalidCode).optional(),
}).superRefine(({ accountKeyId, licenseKey }, ctx) => {
    // A present licenseKey must be a string. Anything else (a number, null, an
    // object) used to fall through to the mint path, so the buyer paid for a
    // brand-new wallet instead of topping up theirs (#2081). Refuse it before
    // any database or Stripe call. Never coerce it with String(): that would
    // look up a key the buyer never typed.
  if (accountKeyId === undefined && licenseKey !== undefined && typeof licenseKey !== "string")
    ctx.addIssue({ code: "custom", message: "licenseKey must be a string" });
});

export async function POST(req: Request) {
  const limited = await rateLimitGate(
    checkoutRateLimiter,
    getClientIPFromHeaders(req.headers),
    "POST /api/checkout/credits",
  );

  if (limited) return limited;

  let body: unknown;

  try {
    const text = await readBoundedText(req, MAX_BODY_BYTES);

    if (text instanceof Response) return text;
    body = JSON.parse(text);
  } catch (err) {
    console.error(
      "Credit checkout: request JSON did not parse",
      unparseableRequestFields(req, err),
    );

    return Response.json(
      { error: "Invalid request body" },
      { status: 400 },
    );
  }

  try {
    const parsed = purchase.safeParse(isRecord(body) && !Array.isArray(body) ? body : {});
    if (!parsed.success) {
      return Response.json({ error: parsed.error.issues[0].message }, { status: 400 });
    }
    const { licenseKey, accountKeyId, amount, email, code } = parsed.data;
    const byId = accountKeyId !== undefined;

    const { creditAmount, creditCents, feeCents } = computeCreditPurchase(
      amount
    );

    const siteUrl =
      process.env.NEXT_PUBLIC_SITE_URL || "https://hyperwhisper.com";

    // Optional license key: when supplied, this is a top-up of an existing
    // wallet; when absent, the webhook mints a brand-new key on payment.
    // Trim first: a whitespace-only key must NOT count as "present" (which would
    // skip the mint path and then fail the key lookup). Normalize once and use the
    // trimmed value everywhere below.
    const normalizedLicenseKey =
      !byId && typeof licenseKey === "string" && licenseKey.trim().length > 0
        ? licenseKey.trim()
        : undefined;
    const isTopUp = byId || normalizedLicenseKey !== undefined;

    // Mint path only: a guest-supplied email to prefill at checkout. Loose
    // format check — Stripe re-validates and the buyer can still edit it. The
    // webhook mints/emails the key off the email Stripe ultimately collects.
    const guestEmail =
      !isTopUp &&
      typeof email === "string" &&
      /^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(email.trim())
        ? email.trim().toLowerCase()
        : undefined;

    const metadata: Record<string, string> = {
      purchase_type: "credits",
      credit_amount: creditAmount.toString(),
      fee_cents: feeCents.toString(),
    };

    // Resolve the Stripe customer for the top-up path so credits attach to the
    // same customer/email. The mint path lets Stripe collect the email itself.
    let stripeCustomerId: string | undefined;

    if (isTopUp) {
      // A NUL byte would make Postgres throw and land in the 500 below (#2079).
      if (
        normalizedLicenseKey !== undefined &&
        !isLookupableLicenseKey(normalizedLicenseKey)
      ) {
        return Response.json(
          { error: "Invalid license key" },
          { status: 400 }
        );
      }

      const license =
        normalizedLicenseKey === undefined
          ? await findSessionKey(req, accountKeyId)
          : await findAccountByKey(normalizedLicenseKey);

      if (!license) {
        console.error(
          "License lookup failed for key:",
          normalizedLicenseKey?.substring(0, 7) ?? "(by id)"
        );
        return Response.json(
          { error: "Invalid license key" },
          { status: 400 }
        );
      }

      // Reject non-granted (e.g. revoked) licenses: credits added to them would
      // be unusable because /api/license/credits refuses to validate or deduct
      // them.
      if (license.status !== "granted") {
        return Response.json(
          { error: `License is ${license.status}` },
          { status: 400 }
        );
      }

      // A temporary test key ends within the hour, and bought credits with it.
      if (license.expiresAt) {
        return Response.json(
          { error: "This is a temporary test key; it cannot be topped up." },
          { status: 400 }
        );
      }

      const email = license.email;
      if (!email) {
        return Response.json(
          { error: "License has no email associated" },
          { status: 400 }
        );
      }

      metadata.license_key = maskAccountKey(license.key);
      // The webhook resolves the top-up by this id first: the key string can
      // be rotated while the Stripe page is open, the row id cannot.
      metadata.account_key_id = license.id;

      // Find or create the Stripe customer by email and cache it on the license.
      // The cached customer is reused only while it still belongs to the
      // license's email: after an admin email move it is the OLD address's
      // customer, and billing it sends the receipt there (#2460).
      stripeCustomerId = license.stripeCustomerId ?? undefined;
      if (
        stripeCustomerId &&
        !(await stripeCustomerBelongsTo(stripeCustomerId, email))
      ) {
        stripeCustomerId = undefined;
      }
      if (!stripeCustomerId) {
        const existingCustomers = await stripe.customers.list({
          email,
          limit: 1,
        });

        if (existingCustomers.data.length > 0) {
          stripeCustomerId = existingCustomers.data[0].id;
        } else {
          const newCustomer = await stripe.customers.create({
            email,
            metadata: { account_key_id: license.id },
          });
          stripeCustomerId = newCustomer.id;
        }

        await updateAccountKey(license.id, { stripeCustomerId });
      }
    }

    // Never silently fall back to a full-price session for a promo link.
    const promotionId = code
      ? await findPromotionId(code, stripeCustomerId)
      : null;

    if (code && !promotionId) {
      return Response.json({ error: invalidCode }, { status: 400 });
    }

    // Create Stripe Checkout Session
    // @ts-expect-error - managed_payments is in private preview
    const session = await stripe.checkout.sessions.create({
      mode: "payment",
      // Top-up: attach to the resolved customer. Mint: always create a customer
      // during checkout, prefilling the guest email when one was supplied.
      ...(stripeCustomerId
        ? { customer: stripeCustomerId }
        : {
            customer_creation: "always",
            ...(guestEmail ? { customer_email: guestEmail } : {}),
          }),
      line_items: [
        {
          price_data: {
            currency: "usd",
            product_data: {
              name: "HyperWhisper Cloud credits",
              description: `${creditAmount.toLocaleString()} credits`,
              // Managed Payments requires every line item's product to carry a
              // tax_code. txcd_10000000 = "General - Electronically Supplied
              // Services", which fits prepaid credits for a cloud STT service.
              tax_code: "txcd_10000000",
            },
            unit_amount: creditCents,
          },
          quantity: 1,
        },
        {
          price_data: {
            currency: "usd",
            product_data: {
              name: "Cloud processing fee (6%)",
              description: "Non-refundable HyperWhisper Cloud processing fees",
              // Same Managed Payments requirement: the fee line needs a tax_code.
              tax_code: "txcd_10000000",
            },
            unit_amount: feeCents,
          },
          quantity: 1,
        },
      ],

      ...(promotionId
        ? { discounts: [{ promotion_code: promotionId }] }
        : { allow_promotion_codes: true }),

      // Metadata for webhook processing
      metadata,

      // Managed Payments: Stripe handles tax, invoicing, and compliance
      managed_payments: { enabled: true },

      // Land on the public confirmation page (works for guests, who have no
      // account yet). It only personalizes copy from `credits` — entitlement is
      // always enforced server-side via the webhook-minted key.
      success_url: `${siteUrl}/purchase-success?session_id={CHECKOUT_SESSION_ID}&credits=${creditAmount}`,
      cancel_url: `${siteUrl}/credits`,
    });

    // Return checkout URL to client
    if (session.url) {
      return Response.json({
        checkoutUrl: session.url,
      });
    } else {
      throw new Error("No checkout URL returned from Stripe");
    }
  } catch (error) {
    console.error("Credit checkout error:", describeDbError(error));

    // No `details`: the throw's own message stays in the server log above. A
    // DB error's message is its SQL plus the bound key and email (#1049), and a
    // Stripe error's names the customer id and the key mode (#2311). No caller
    // reads the field.
    return Response.json(
      { error: "Failed to create checkout session" },
      { status: 500 }
    );
  }
}
