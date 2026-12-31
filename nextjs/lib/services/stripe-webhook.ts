import Stripe from "stripe";
import { z } from "zod";
import { stripe } from "@/lib/clients/stripe";
import { emailService } from "@/lib/services/email";
import { generateLicenseKey } from "@/lib/services/license-key";
import { emailTag } from "@/lib/shared/redact";
import { holdPaymentForReview } from "@/lib/services/payment-review-alert";
import { refundedCreditsTotal } from "@/lib/services/credit-refund";
import { CREDITS_PER_DOLLAR } from "@/src/server/http/api/checkout/credits/validation";
import type { AccountKeyRow } from "@/src/lib/db-layer";
import { ACCOUNT_KEY_DELETED_STATUS } from "@/lib/account-key-limits";
import { maskAccountKey } from "@/src/lib/account-key-fingerprint";
import { ACCOUNT_NOT_FOUND, findPaymentReview } from "@/src/lib/payment-reviews";
import {
  dbErrorCode,
  dbErrorConstraint,
  describeDbError,
} from "@/lib/shared/db-error";
import {
  findAccountByKey,
  findAccountById,
  findAccountsByStripeCustomer,
  getAccountKeysByEmail,
  findAccountByStripeSession,
  insertAccountKey,
  getOrCreateUser,
  grantCreditsForStripeEvent,
  hasPendingTopUpReceipt,
  claimTopUpReceipt,
  finishTopUpReceipt,
  refundCreditGrant,
  hasProcessedStripeObject,
  getCreditBalance,
} from "@/src/lib/db-layer";

/** The same id check `customer.rotateAccountKey` applies to its input. */
const accountKeyId = z.string().uuid();

/**
 * The Account Key a top-up checkout was opened for, or null.
 *
 * The key string can change under an open checkout: the owner may rotate the
 * key between opening the Stripe page and paying. So, in order:
 * 1. by ROW ID (`metadata.account_key_id`), which never changes;
 * 2. by the key string (`metadata.license_key`), for a checkout opened before
 *    the id was written, if no rotation happened. Checkouts now carry only the
 *    start of the key there (#2012), which matches no row;
 *    (A row found by 1 or 2 that the owner deleted resolves to the user's
 *    newest live key: `liveSiblingIfDeleted`.)
 * 3. by the session's Stripe customer. Checkouts opened before the id was
 *    written carry only the string, which a rotation kills, but every top-up
 *    checkout runs under the customer cached on its key row
 *    (`src/server/http/api/checkout/credits/route.ts`), and a rotation keeps that. Used
 *    only when every row billed to that customer belongs to one user, since
 *    credits are the user's; the newest granted row wins.
 */
async function findTopUpAccount(
  session: Pick<Stripe.Checkout.Session, "metadata" | "customer">,
): Promise<AccountKeyRow | null> {
  const id = session.metadata?.account_key_id;

  if (id && accountKeyId.safeParse(id).success) {
    const byId = await findAccountById(id);

    if (byId) return liveSiblingIfDeleted(byId);
  }

  const key = session.metadata?.license_key;
  const byKey = key ? await findAccountByKey(key) : null;

  if (byKey) return liveSiblingIfDeleted(byKey);

  const customerId = stripeId(session.customer);

  if (!customerId) return null;

  const rows = await findAccountsByStripeCustomer(customerId);

  if (rows.length === 0) return null;
  // Ambiguous: the credits could land on the wrong user. Left unresolved, so
  // the payment is held for a person (#3020).
  if (new Set(rows.map((r) => r.userId)).size > 1) return null;

  return rows.find((r) => r.status === "granted") ?? rows[0];
}

/**
 * A top-up checkout opened on a key the owner has since deleted from the
 * dashboard lands on the same user's newest live key instead: credits belong
 * to the user, not the key, and the owner always keeps one live key. Any
 * other status (revoked, refunded) is returned as is, and the top-up is held
 * for a person. With no live sibling (an admin revoked the rest), the deleted
 * row is returned and held too.
 */
async function liveSiblingIfDeleted(
  row: AccountKeyRow,
): Promise<AccountKeyRow> {
  if (row.status !== ACCOUNT_KEY_DELETED_STATUS) return row;

  const live = (await getAccountKeysByEmail(row.email)).find(
    (k) => k.userId === row.userId && k.status === "granted",
  );

  return live ?? row;
}

/** Why a refunded top-up's key row could not be found, for logs (never the full key). */
function missingTopUpAccount(licenseKey: string): string {
  return `top-up licence ${licenseKey.substring(0, 7)}... not found by row id, key or Stripe customer (deleted, or its key was rotated)`;
}

/** The id of a Stripe object that an event names or carries in full. */
function stripeId(
  value: string | { id: string } | null | undefined,
): string | null {
  return typeof value === "string" ? value : (value?.id ?? null);
}

/**
 * Stripe Webhook Handlers
 *
 * Service module for processing Stripe webhook events.
 * Handles credit purchases and their refunds. The standalone licence purchase,
 * and the $5 credit it granted, are gone (#793).
 */

/**
 * Used by the credit mint path only. A concurrent delivery of the same
 * Checkout Session inserted its key row first: a 23505 on the unique
 * stripe_session_id index, and ONLY that. On a match the mint path re-reads
 * the row by session id and grants onto it; if that re-read finds nothing it
 * throws "Failed to resolve minted license" (a 500, so Stripe retries).
 * A 23505 on any other account_keys unique index (the key itself, the Polar
 * id) is not a duplicate delivery: the re-read would find no row for this
 * session, and the real insert error would be hidden behind that generic
 * throw (#1039 review). So it, and an error that names no constraint, are
 * rethrown as they are: the route answers 500, Stripe retries, and the
 * retry's session lookup finds the row if there is one.
 */
const STRIPE_SESSION_INDEX = "idx_account_keys_stripe_session";

function isDuplicateSessionInsert(err: unknown): boolean {
  return (
    dbErrorCode(err) === "23505" &&
    dbErrorConstraint(err) === STRIPE_SESSION_INDEX
  );
}

/**
 * Process a completed credit purchase.
 *
 * Two paths, decided by whether the checkout carried a license key:
 * - TOP-UP (`metadata.license_key` present): add credits to the existing key.
 * - MINT (`metadata.license_key` absent): a guest bought credits with no key,
 *   so we mint one, grant the credits, and email the new key. This is now the
 *   only way to obtain a key (the standalone license product is retired).
 *
 * CRITICAL: idempotent. Stripe may deliver the same event multiple times.
 * Mint dedupes on license_keys.stripe_session_id; the grant dedupes on
 * stripe_processed_events(stripe_object_id = session.id).
 */
export async function handleCreditPurchase(
  session: Stripe.Checkout.Session,
  eventId: string,
  eventType = "checkout.session.completed"
): Promise<void> {
  const licenseKey = session.metadata?.license_key;
  const creditAmount = parseInt(session.metadata?.credit_amount || "0", 10);

  if (!creditAmount || creditAmount <= 0) {
    throw new Error(
      `Invalid credit amount in metadata: ${session.metadata?.credit_amount}`
    );
  }

  // no_payment_required: a 100%-off promotion code paid the whole order (#2055).
  if (session.payment_status !== "paid" && session.payment_status !== "no_payment_required") {
    console.log(
      `Skipping credit purchase for session ${session.id}: payment_status=${session.payment_status}`
    );
    return;
  }

  if (licenseKey) {
    await handleCreditTopUp(session, eventId, eventType, licenseKey, creditAmount);
  } else {
    await handleCreditMint(session, eventId, eventType, creditAmount);
  }
}

/**
 * Top-up path: grant credits to an existing license key and email a receipt.
 */
async function handleCreditTopUp(
  session: Stripe.Checkout.Session,
  eventId: string,
  eventType: string,
  licenseKey: string,
  creditAmount: number
): Promise<void> {
  console.log(
    `Processing credit top-up: ${creditAmount} credits for license ${licenseKey.substring(0, 7)}...`
  );

  // Already in a person's hands (#3020): they refund or grant it themselves, so
  // a key that works again meanwhile must not be credited as well.
  const held = await findPaymentReview(session.id);
  const license = await findTopUpAccount(session);

  // The money is taken and there is nowhere to put the credits: no account, or
  // a key whose credits could not be spent. Asking Stripe to try again would
  // change nothing, so the payment is saved for a person to decide.
  if (held || !license || license.status !== "granted") {
    // Read after the account: a delivery that credited this payment before the
    // key stopped working is visible by now. Holding it would ask a person to
    // refund or grant what the customer already has.
    if (await hasProcessedStripeObject(session.id)) {
      console.log(
        `Credit top-up already processed for session ${session.id}, skipping`
      );
      return;
    }

    await holdPaymentForReview(
      held ?? {
        stripeSessionId: session.id,
        reason: license?.status ?? ACCOUNT_NOT_FOUND,
        amountTotal: session.amount_total ?? null,
        currency: session.currency ?? null,
        creditAmount,
        accountKeyId:
          license?.id ?? session.metadata?.account_key_id ?? null,
        // Without a row: what the checkout carried, a hint already or (before
        // #2012) the key.
        keyHint: license
          ? maskAccountKey(license.key)
          : `${licenseKey.substring(0, 7)}…`,
      },
      {
        paymentIntentId: stripeId(session.payment_intent),
        customerEmail:
          license?.email ??
          session.customer_details?.email ??
          session.customer_email ??
          null,
      },
    );

    return;
  }

  // Idempotently record the checkout session and atomically grant credits.
  const grantResult = await grantCreditsForStripeEvent({
    eventId,
    eventType,
    stripeObjectId: session.id,
    userId: license.userId,
    creditAmount,
    topUpReceipt: true,
    // Explicit (matches the mint path); the refund clawback resolves grants by
    // (sourceType, sourceId), so keep both paths writing the same provenance.
    sourceType: "stripe_credit_pack",
    sourceId: session.id,
  });

  if (grantResult === "processed") {
    console.log(`Credits added: ${creditAmount} for session ${session.id}`);
  } else if (!(await hasPendingTopUpReceipt(session.id, license.userId))) {
    console.log(
      `Credit top-up already processed for session ${session.id}, skipping`
    );
    return;
  }

  const customerEmail = license.email;
  const customerName =
    session.customer_details?.name || customerEmail?.split("@")[0] || "Customer";

  await sendTopUpReceipt(
    session.id,
    license,
    creditAmount,
    customerEmail,
    customerName,
  );
}

async function sendTopUpReceipt(
  sessionId: string,
  license: AccountKeyRow,
  creditAmount: number,
  customerEmail: string,
  customerName: string,
): Promise<void> {
  // Leave the receipt pending if the balance read fails. Only one delivery
  // can move it to sending, even if both deliveries read the balance.
  const newBalance = await getCreditBalance(license.userId);
  const grantId = await claimTopUpReceipt(sessionId, license.userId);

  if (!grantId) return;

  let sent = false;

  try {
    const emailResult = await emailService.sendCreditTopUp({
      customerName,
      customerEmail,
      // The row's current key, not the checkout's: it may have been rotated.
      licenseKey: license.key,
      creditAmount,
      newBalance,
      productName: "HyperWhisper",
      supportEmail: "hi@support.hyperwhisper.com",
    });

    sent = emailResult.success;
    if (!sent) {
      console.error(`Failed to send top-up email: ${emailResult.error}`);
    }
  } finally {
    await finishTopUpReceipt(grantId, sent);
  }
}

/**
 * Mint path: a guest bought credits with no key. Generate a key, grant the
 * credits onto it, and email the key + starting balance.
 *
 * Idempotency: license insert is guarded by the unique stripe_session_id index
 * (we look it up first, and catch a concurrent insert's 23505); the credit
 * grant is independently idempotent on session.id, so it is safe to (re)run on
 * every delivery — retries never double-grant and always converge to a key with
 * the credits attached.
 */
async function handleCreditMint(
  session: Stripe.Checkout.Session,
  eventId: string,
  eventType: string,
  creditAmount: number
): Promise<void> {
  const customerEmail = session.customer_details?.email;
  const customerName =
    session.customer_details?.name || customerEmail?.split("@")[0] || "Customer";
  const stripeCustomerId = stripeId(session.customer);

  if (!customerEmail) {
    throw new Error("No customer email in credit checkout session");
  }
  // Logs carry a hash tag of the address, never the address itself (#717).
  const customerTag = emailTag(customerEmail);

  console.log(`Processing credit purchase by ${customerTag}`);

  // STEP 1: Resolve the license for this session (existing on retry, else mint).
  let license = await findAccountByStripeSession(session.id);

  // Pool by email: a guest who buys with an email that ALREADY owns a granted
  // key should top that key up, not get a second key with a split balance.
  // Only when the session hasn't already resolved a license (retry-safe), and
  // only for granted keys (a revoked key is dead — mint a fresh one instead).
  if (!license) {
    // An email can own several keys (e.g. a revoked key plus a live one), so
    // scan all of them newest-first and pool into the most recent GRANTED key.
    // (findFirst-by-email could hand back the dead revoked row and wrongly mint
    // a second key with a split balance.)
    const existingKeys = await getAccountKeysByEmail(
      customerEmail.toLowerCase().trim()
    );
    const existing = existingKeys.find((k) => k.status === "granted");
    if (existing) {
      license = existing;
    }
  }

  if (!license) {
    // Generate a unique license key with collision check.
    let licenseKey = "";
    const maxAttempts = 10;
    for (let attempt = 1; ; attempt++) {
      licenseKey = generateLicenseKey();
      const collision = await findAccountByKey(licenseKey);
      if (!collision) break;
      console.warn(`License key collision detected, retrying... (${attempt})`);
      if (attempt >= maxAttempts) {
        throw new Error("Failed to generate unique license key after max attempts");
      }
    }

    const user = await getOrCreateUser(customerEmail, {
      name: customerName,
      ...(stripeCustomerId ? { stripeCustomerId } : {}),
    });
    if (!user) {
      throw new Error(`Failed to create user for ${customerTag}`);
    }

    try {
      license = await insertAccountKey({
        key: licenseKey,
        email: customerEmail.toLowerCase().trim(),
        userId: user.id,
        stripeCustomerId,
        stripeSessionId: session.id,
        status: "granted",
      });
    } catch (insertError: unknown) {
      // Concurrent webhook delivery inserted the row first (unique
      // stripe_session_id): fall back to the existing row.
      if (isDuplicateSessionInsert(insertError)) {
        console.log("License already inserted by concurrent request");
        license = await findAccountByStripeSession(session.id);
      } else {
        console.error(
          "Failed to store license key:",
          describeDbError(insertError),
        );
        throw insertError;
      }
    }
  }

  if (!license) {
    throw new Error(`Failed to resolve minted license for session ${session.id}`);
  }

  const mintedByThisSession = license.stripeSessionId === session.id;

  // STEP 2: Grant the purchased credits (no included bundle on credit purchases).
  // Idempotent on session.id, so safe to run on every delivery.
  const grantResult = await grantCreditsForStripeEvent({
    eventId,
    eventType,
    stripeObjectId: session.id,
    userId: license.userId,
    creditAmount,
    topUpReceipt: !mintedByThisSession,
    sourceType: "stripe_credit_pack",
    sourceId: session.id,
  });

  if (
    grantResult === "duplicate" &&
    (mintedByThisSession ||
      !(await hasPendingTopUpReceipt(session.id, license.userId)))
  ) {
    console.log(
      `Credit purchase already processed for session ${session.id}, skipping email`
    );
    return;
  }

  // STEP 3: Email. A key this session minted gets the mint email, the only
  // email that carries the full key. A key minted earlier (pooled by email)
  // gets a top-up receipt with the new balance: the buyer already has it.
  // Decided from the row's stripe_session_id, never from which lookup found
  // it: a concurrent delivery of this same session can miss the session
  // lookup, then find the key the other delivery just minted by email, and
  // win the grant. It must still send the mint email (#2947).
  if (!mintedByThisSession) {
    if (grantResult === "processed") {
      console.log(
        `Pooled ${creditAmount} credits into existing key ${license.key.substring(0, 7)}... for ${customerTag}`,
      );
    }
    await sendTopUpReceipt(
      session.id,
      license,
      creditAmount,
      customerEmail,
      customerName,
    );
    return;
  }

  console.log(
    `Minted license ${license.key.substring(0, 7)}... with ${creditAmount} credits for ${customerTag}`
  );

  const emailResult = await emailService.sendCreditMint({
    customerName,
    customerEmail,
    licenseKey: license.key,
    creditAmount,
    productName: "HyperWhisper",
    supportEmail: "hi@support.hyperwhisper.com",
  });

  if (!emailResult.success) {
    console.error(`Failed to send mint email: ${emailResult.error}`);
  }
}

/**
 * Process a charge refund.
 *
 * Only "credits" purchases are acted on: the refund deducts the granted
 * credits from the balance. Any other purchase type is logged and skipped.
 *
 * REFUND SCOPE: acts on ANY refund. The refund removes unused credits at the
 * price the buyer paid (tax and the non-refundable fee excluded, promo
 * discount applied), from that purchase's grant only. See
 * `refundedCreditsTotal` and `refundCreditGrant` (#1351).
 *
 * TRACE PATH:
 * Charge -> PaymentIntent -> Checkout Session -> credit grant (source_id)
 *
 * IDEMPOTENCY:
 * A credit refund passes the grant's cumulative reversed total
 * (`reversedCents`: Stripe's cumulative amount_refunded PLUS every lost
 * dispute on the charge, #2482) and the grant's refunded_amount records it,
 * so a retried or repeated charge.refunded event never double-deducts. Never
 * pass bare amount_refunded: after a lost dispute it is below the recorded
 * total, and the ledger would read a real refund as a duplicate.
 */
export async function handleChargeRefunded(
  charge: Stripe.Charge
): Promise<void> {
  console.log(
    `Processing refund for charge ${charge.id} (${charge.amount_refunded}/${charge.amount})`
  );
  await reverseCreditCharge(charge, null);
}

/**
 * Process a closed dispute (chargeback) (#2482).
 *
 * Only a LOST dispute takes credits back: the bank returned the money to the
 * buyer, so the pack is reversed like a refund of the disputed amount. `won`,
 * `warning_closed` and any other outcome leave the pack alone, and so does an
 * open dispute (`charge.dispute.created` / `funds_withdrawn` are not routed
 * here): the merchant may still win it.
 *
 * It shares the refund's trace (charge -> PaymentIntent -> Checkout Session
 * -> grant), its missing-grant retry and its spent-credit shortfall, and the
 * same running total (`reversedCents`), so refunds and lost disputes on one
 * charge add up in any order, and a re-delivered event takes nothing more.
 */
export async function handleDisputeClosed(
  dispute: Stripe.Dispute
): Promise<void> {
  if (dispute.status !== "lost") {
    console.log(
      `Dispute ${dispute.id} closed as ${dispute.status}, no credits taken back`
    );
    return;
  }

  const charge =
    typeof dispute.charge === "string"
      ? await stripe.charges.retrieve(dispute.charge)
      : dispute.charge;
  console.log(
    `Processing lost dispute ${dispute.id} on charge ${charge.id} (${dispute.amount}/${charge.amount})`
  );
  await reverseCreditCharge(charge, dispute);
}

/**
 * The cents of a charge the buyer has got back so far: every refund plus
 * every LOST dispute, capped at the charge (#2482). Stripe keeps disputed
 * money out of `amount_refunded`, so a refund event and a dispute event must
 * both count the other, or whichever lands last undercounts and the ledger
 * reads it as a duplicate. `closing` is the dispute whose event is being
 * handled; it counts even if the list has not caught up with it yet.
 */
async function reversedCents(
  charge: Stripe.Charge,
  closing: Stripe.Dispute | null
): Promise<number> {
  let lostCents = 0;
  if (charge.disputed || closing) {
    const disputes = await stripe.disputes.list({ charge: charge.id, limit: 100 });
    for (const d of disputes.data) {
      if (d.status === "lost" && d.id !== closing?.id) lostCents += d.amount;
    }
    if (closing) lostCents += closing.amount;
  }
  return Math.min(charge.amount, (charge.amount_refunded ?? 0) + lostCents);
}

/** Trace a refunded or charged-back charge to its purchase and reverse it. */
async function reverseCreditCharge(
  charge: Stripe.Charge,
  closingDispute: Stripe.Dispute | null
): Promise<void> {
  // STEP 2: Get PaymentIntent ID from the charge
  const paymentIntentId =
    typeof charge.payment_intent === "string"
      ? charge.payment_intent
      : charge.payment_intent?.id;

  if (!paymentIntentId) {
    console.log(
      "No payment_intent on charge, skipping (likely not a Checkout purchase)"
    );
    return;
  }

  // STEP 3: Find the Checkout Session associated with this PaymentIntent
  const sessions = await stripe.checkout.sessions.list({
    payment_intent: paymentIntentId,
    limit: 1,
  });

  if (sessions.data.length === 0) {
    console.log(
      `No checkout session found for payment_intent ${paymentIntentId}`
    );
    return;
  }

  const checkoutSession = sessions.data[0];
  const purchaseType = checkoutSession.metadata?.purchase_type;

  // STEP 4: Route by purchase type.
  if (purchaseType === "credits") {
    // Any refund or lost dispute, partial or full, removes credits at the
    // price paid (#1351, #2482).
    await handleCreditRefund(
      charge,
      checkoutSession,
      await reversedCents(charge, closingDispute)
    );
    return;
  }

  // Any other purchase type (including the retired "license" type, #793)
  // has nothing to reverse here: answer 200 so Stripe does not retry.
  console.log(
    `Refund for unknown purchase type (${purchaseType}), skipping`
  );
}

/**
 * When the credit ledger (migration 0006_fat_husk, journal `when`) came in.
 * A credit pack bought before it has no `stripe_credit_pack` grant: its
 * credits were folded into the account's one `legacy_unknown` grant (#1834).
 */
const CREDIT_LEDGER_STARTED_AT_MS = 1781592905796; // 2026-06-16T06:55:05.796Z

/**
 * A paid top-up whose key does not work is held for review by its checkout
 * event (#3020, live since 2026-12-30T01:28Z). Before that the event failed
 * and Stripe stopped sending it after three days, so an older session may
 * never get a grant or a hold.
 */
const TOP_UP_HOLDS_COVER_FROM_MS = Date.UTC(2026, 11, 27, 1, 28);

/**
 * Why a refunded pack's missing grant will never exist, or null when it may
 * still be minted (#1834). Only facts the code can check count; no time window:
 * - a top-up held for a person, whatever its key looks like by now (#3020);
 * - a top-up older than the holds whose licence row is missing or not granted.
 *   A newer one is still open: its checkout event has yet to arrive, and would
 *   grant the refunded credits if the account has a working key by then;
 * - a session created before the credit ledger (a `legacy_unknown` pack: the
 *   refund takes nothing back from that grant, as before #1801);
 * - a session whose completed event is already processed, yet no grant exists.
 */
async function permanentMissingGrantReason(
  checkoutSession: Stripe.Checkout.Session
): Promise<string | null> {
  const createdMs =
    typeof checkoutSession.created === "number"
      ? checkoutSession.created * 1000
      : null;
  if (createdMs !== null && createdMs < CREDIT_LEDGER_STARTED_AT_MS) {
    return "the pack was bought before the credit ledger (legacy_unknown grant)";
  }

  if (await findPaymentReview(checkoutSession.id)) {
    return "the payment was held for review and never credited";
  }

  const licenseKey = checkoutSession.metadata?.license_key;
  if (
    licenseKey &&
    createdMs !== null &&
    createdMs < TOP_UP_HOLDS_COVER_FROM_MS
  ) {
    const license = await findTopUpAccount(checkoutSession);
    if (!license) return missingTopUpAccount(licenseKey);
    if (license.status !== "granted") {
      return `top-up licence ${licenseKey.substring(0, 7)}... is ${license.status}`;
    }
  }

  if (await hasProcessedStripeObject(checkoutSession.id)) {
    return "its checkout event was already processed but no grant exists";
  }

  return null;
}

/**
 * Reverse a refunded or charged-back credit-pack purchase, in whole or in part.
 *
 * Turns the charge's cumulative reversed cents (`reversedCents`) into the grant's cumulative
 * refunded credits at the price paid, then lets `refundCreditGrant` remove
 * the part not yet recorded, from that grant only. Idempotent: the same
 * cumulative total twice removes nothing the second time.
 */
async function handleCreditRefund(
  charge: Stripe.Charge,
  checkoutSession: Stripe.Checkout.Session,
  reversedCents: number
): Promise<void> {
  // license_key is only present on top-ups; minted credit purchases carry none.
  // The clawback is keyed on the checkout session id (the grant's source_id),
  // so it works for both paths — license_key is informational only here.
  const licenseKey = checkoutSession.metadata?.license_key;
  const creditAmount = parseInt(
    checkoutSession.metadata?.credit_amount || "0",
    10
  );

  if (!creditAmount || creditAmount <= 0) {
    console.error(
      `Credit refund for session ${checkoutSession.id}: invalid metadata (credit_amount=${checkoutSession.metadata?.credit_amount}), skipping`
    );
    return;
  }

  const feeCents = parseInt(checkoutSession.metadata?.fee_cents || "0", 10);
  // The session's totals are what the buyer paid: after any promo discount,
  // with tax. A session without them (never seen in practice) falls back to
  // the charge itself with no tax.
  const amountTotal = checkoutSession.amount_total ?? charge.amount;
  const amountTax = checkoutSession.total_details?.amount_tax ?? 0;
  const refundedCredits = refundedCreditsTotal({
    grantCredits: creditAmount,
    listCreditCents: (creditAmount * 100) / CREDITS_PER_DOLLAR,
    listFeeCents: Number.isFinite(feeCents) ? feeCents : 0,
    amountTotal,
    amountTax,
    amountRefunded: reversedCents,
  });

  if (refundedCredits <= 0) {
    console.log(
      `Refund ${reversedCents}/${charge.amount} on charge ${charge.id} is worth no credits for session ${checkoutSession.id}, skipping`
    );
    return;
  }

  const refundGrant = () =>
    refundCreditGrant({
      sourceType: "stripe_credit_pack",
      sourceId: checkoutSession.id,
      refundedCreditsTotal: refundedCredits,
    });
  let result = await refundGrant();

  if (result.status === "not_found") {
    const reason = await permanentMissingGrantReason(checkoutSession);
    // The mint commits the grant and its processed-event row together, so a
    // mint that committed between the first lookup and the reason check is
    // visible now: look once more before calling the miss permanent.
    if (reason) result = await refundGrant();
    if (result.status === "not_found") {
      if (reason) {
        // A grant that will never exist: log why and answer 200 (#1834).
        // Nothing is taken back, from this pack or from any other grant.
        console.warn(
          `Refund on charge ${charge.id} for session ${checkoutSession.id} took back no credits: ${reason}`
        );
        return;
      }

      // Otherwise the refund arrived before checkout.session.completed
      // minted the grant (the mint is still in Stripe's retry queue). Throw
      // so the route answers 500 and Stripe re-sends this refund; the retry
      // after the mint removes the credits once, because refundCreditGrant
      // dedupes on the running total (#1798).
      throw new Error(
        `No credit grant yet for session ${checkoutSession.id} (charge ${charge.id}); retrying`
      );
    }
  }

  if (result.status === "duplicate") {
    console.log(
      `Credit refund already processed for charge ${charge.id} (${refundedCredits} credits refunded in total), skipping`
    );
    return;
  }

  const licenseHint = licenseKey ? ` (license ${licenseKey.substring(0, 7)}...)` : "";
  console.log(
    `Refunded ${result.refundedAmount} credits (${refundedCredits}/${creditAmount} in total) for charge ${charge.id}${licenseHint}; removed ${result.removedAmount} from the grant`
  );

  // The policy refunds only unused credits. A refund worth more than the
  // grant had left cannot be taken from another grant (#1351), so the gap is
  // left here for support to see.
  const shortfall = result.refundedAmount - result.removedAmount;
  if (shortfall > 0) {
    console.warn(
      `Refund on charge ${charge.id} is worth ${shortfall} more credits than session ${checkoutSession.id}'s grant had left; those credits were already spent`
    );
  }
}
