/**
 * Behaviour tests for `lib/services/stripe-webhook.ts` — the module that turns
 * a Stripe event into a license key, a credit grant or a credit refund. It was at
 * 0% line coverage, and it is the only place in the website where money
 * becomes entitlement.
 *
 * Every collaborator is replaced at the module boundary (see
 * `stripe-webhook-harness.ts`). The module under test is the real one.
 */
import assert from "node:assert/strict";
import test, { after, before, beforeEach } from "node:test";

import type Stripe from "stripe";

import {
  accountKeyRow,
  behaviour,
  calls,
  loadWebhook,
  logLines,
  resetHarness,
  restoreWebhookLogging,
  silenceWebhookLogging,
} from "./stripe-webhook-harness";
import { SESSION_INDEX, leakyDbError, leakyLines } from "./db-error-fixture";

type Webhook = Awaited<ReturnType<typeof loadWebhook>>;

let webhook: Webhook;
const handleCreditPurchase: Webhook["handleCreditPurchase"] = (...args) =>
  webhook.handleCreditPurchase(...args);
const handleChargeRefunded: Webhook["handleChargeRefunded"] = (...args) =>
  webhook.handleChargeRefunded(...args);

function checkoutSession(
  overrides: Record<string, unknown> = {},
): Stripe.Checkout.Session {
  return {
    id: "cs_1",
    customer: "cus_1",
    customer_details: { email: "Buyer@Example.com ", name: "Buyer" },
    payment_status: "paid",
    metadata: {},
    ...overrides,
  } as unknown as Stripe.Checkout.Session;
}

function charge(overrides: Record<string, unknown> = {}): Stripe.Charge {
  return {
    id: "ch_1",
    amount: 1_000,
    amount_refunded: 1_000,
    payment_intent: "pi_1",
    ...overrides,
  } as unknown as Stripe.Charge;
}

before(async () => {
  silenceWebhookLogging();
  webhook = await loadWebhook();
});
after(restoreWebhookLogging);
beforeEach(resetHarness);

// ---------------------------------------------------------------------------
// handleCreditPurchase — gates
// ---------------------------------------------------------------------------

test("a credit purchase with no credit_amount metadata is rejected", async () => {
  await assert.rejects(handleCreditPurchase(checkoutSession(), "evt_1"), {
    message: "Invalid credit amount in metadata: undefined",
  });

  assert.deepEqual(calls.grantCreditsForStripeEvent, []);
});

test("a credit purchase with a non-positive credit_amount is rejected", async () => {
  await assert.rejects(
    handleCreditPurchase(checkoutSession({ metadata: { credit_amount: "-500" } }), "evt_1"),
    { message: "Invalid credit amount in metadata: -500" },
  );

  assert.deepEqual(calls.grantCreditsForStripeEvent, []);
});

test("an unpaid credit checkout grants nothing", async () => {
  await handleCreditPurchase(
    checkoutSession({ payment_status: "unpaid", metadata: { credit_amount: "500" } }),
    "evt_1",
  );

  assert.deepEqual(calls.grantCreditsForStripeEvent, []);
  assert.deepEqual(calls.emails, []);
});

// ---------------------------------------------------------------------------
// handleCreditPurchase — top-up path (metadata.license_key present)
// ---------------------------------------------------------------------------

test("a top-up grants the credits against the session and emails the new balance", async () => {
  behaviour.byEmail.set("owner@example.com", [
    accountKeyRow({ key: "HW-OWNED-0001", email: "owner@example.com", userId: "user_9" }),
  ]);
  behaviour.creditBalance = 7_500;

  await handleCreditPurchase(
    checkoutSession({
      metadata: { license_key: "HW-OWNED-0001", credit_amount: "2500" },
    }),
    "evt_top",
    "checkout.session.async_payment_succeeded",
  );

  assert.deepEqual(calls.grantCreditsForStripeEvent, [
    {
      eventId: "evt_top",
      eventType: "checkout.session.async_payment_succeeded",
      stripeObjectId: "cs_1",
      userId: "user_9",
      creditAmount: 2_500,
      topUpReceipt: true,
      sourceType: "stripe_credit_pack",
      sourceId: "cs_1",
    },
  ]);
  assert.equal(calls.emails.length, 1);
  assert.equal(calls.emails[0].kind, "topup");
  assert.equal(calls.emails[0].payload.newBalance, 7_500);
  assert.equal(calls.emails[0].payload.creditAmount, 2_500);
  assert.equal(calls.emails[0].payload.licenseKey, "HW-OWNED-0001");
});

test("a top-up started before a key rotation still lands, found by the row id", async () => {
  // The checkout recorded the key string at the time; the owner rotated it
  // before Stripe called back. The row id in the metadata still finds them,
  // and the receipt names the CURRENT key, not the dead one.
  const rowId = "5f0c6a52-6c44-4f7e-9a39-0d3c1b8a9e21";
  behaviour.byEmail.set("owner@example.com", [
    accountKeyRow({ id: rowId, key: "HW-NEWK-0001", email: "owner@example.com", userId: "user_9" }),
  ]);

  await handleCreditPurchase(
    checkoutSession({
      metadata: { license_key: "HW-OLDK-0001", account_key_id: rowId, credit_amount: "500" },
    }),
    "evt_rotated",
    "checkout.session.completed",
  );

  assert.deepEqual(calls.findAccountById, [rowId]);
  assert.equal(calls.grantCreditsForStripeEvent.length, 1);
  assert.equal(calls.grantCreditsForStripeEvent[0].userId, "user_9");
  assert.equal(calls.emails[0].payload.licenseKey, "HW-NEWK-0001");
});

test("a top-up opened on a key the owner since deleted lands on their newest live key", async () => {
  // The owner deleted the key from the dashboard between opening the Stripe
  // page and paying. Credits are the user's, so they land; the receipt names
  // a key that works.
  const rowId = "7a1d2c3b-4e5f-4a6b-8c7d-9e0f1a2b3c4d";
  behaviour.byEmail.set("owner@example.com", [
    accountKeyRow({ id: "row_other_user", key: "HW-ELSE-0001", email: "owner@example.com", userId: "user_other" }),
    accountKeyRow({ id: "row_live", key: "HW-LIVE-0001", email: "owner@example.com", userId: "user_9" }),
    accountKeyRow({ id: rowId, key: "HW-GONE-0001", email: "owner@example.com", userId: "user_9", status: "deleted" }),
  ]);

  await handleCreditPurchase(
    checkoutSession({
      metadata: { license_key: "HW-GONE-0001", account_key_id: rowId, credit_amount: "500" },
    }),
    "evt_deleted",
    "checkout.session.completed",
  );

  assert.equal(calls.grantCreditsForStripeEvent.length, 1);
  assert.equal(calls.grantCreditsForStripeEvent[0].userId, "user_9");
  assert.equal(calls.emails[0].payload.licenseKey, "HW-LIVE-0001");
});

test("a top-up on a deleted key with no live sibling is held for a person, as a revoked one is", async () => {
  const rowId = "7a1d2c3b-4e5f-4a6b-8c7d-9e0f1a2b3c4e";
  behaviour.byEmail.set("owner@example.com", [
    accountKeyRow({ id: "row_rev", key: "HW-REVK-0001", email: "owner@example.com", userId: "user_9", status: "revoked" }),
    accountKeyRow({ id: rowId, key: "HW-GONE-0002", email: "owner@example.com", userId: "user_9", status: "deleted" }),
  ]);

  await handleCreditPurchase(
    checkoutSession({
      metadata: { license_key: "HW-GONE-0002", account_key_id: rowId, credit_amount: "500" },
    }),
    "evt_deleted_alone",
  );

  assert.equal(calls.heldForReview.length, 1);
  assert.equal(calls.heldForReview[0].reason, "deleted");
  assert.equal(calls.heldForReview[0].keyHint, "HW-G…");
  assert.deepEqual(calls.grantCreditsForStripeEvent, []);
});

test("a top-up whose account_key_id is not a uuid falls back to the key string", async () => {
  behaviour.byEmail.set("owner@example.com", [
    accountKeyRow({ key: "HW-OWNED-0001", email: "owner@example.com", userId: "user_9" }),
  ]);

  await handleCreditPurchase(
    checkoutSession({
      metadata: { license_key: "HW-OWNED-0001", account_key_id: "not-a-uuid", credit_amount: "500" },
    }),
    "evt_fallback",
    "checkout.session.completed",
  );

  assert.deepEqual(calls.findAccountById, []);
  assert.equal(calls.grantCreditsForStripeEvent.length, 1);
});

test("a top-up against an unknown license key is held for a person", async () => {
  await handleCreditPurchase(
    checkoutSession({ metadata: { license_key: "HW-GHOST-0001", credit_amount: "500" } }),
    "evt_1",
  );

  assert.equal(calls.heldForReview.length, 1);
  assert.equal(calls.heldForReview[0].reason, "account_not_found");
  assert.equal(calls.heldForReview[0].keyHint, "HW-GHOS…");

  assert.deepEqual(calls.grantCreditsForStripeEvent, []);
  assert.deepEqual(calls.findAccountsByStripeCustomer, ["cus_1"]);
});

test("a pre-deploy top-up (key string only) still lands after a rotation, found by its Stripe customer", async () => {
  // Opened before account_key_id was written: only the old key string, which
  // the rotation killed. The checkout ran under the row's cached customer.
  behaviour.byEmail.set("owner@example.com", [
    accountKeyRow({ id: "row_old", key: "HW-OLDREV-01", status: "revoked", userId: "user_9", stripeCustomerId: "cus_9", createdAt: new Date("2026-01-01T00:00:00Z") }),
    accountKeyRow({ id: "row_live", key: "HW-NEWK-0002", userId: "user_9", stripeCustomerId: "cus_9", createdAt: new Date("2026-02-01T00:00:00Z") }),
  ]);

  await handleCreditPurchase(
    checkoutSession({
      customer: "cus_9",
      metadata: { license_key: "HW-ROTATED-01", credit_amount: "500" },
    }),
    "evt_pre_deploy",
  );

  assert.deepEqual(calls.findAccountByKey, ["HW-ROTATED-01"]);
  assert.deepEqual(calls.findAccountsByStripeCustomer, ["cus_9"]);
  assert.equal(calls.grantCreditsForStripeEvent.length, 1);
  assert.equal(calls.grantCreditsForStripeEvent[0].userId, "user_9");
  // The granted row, and the receipt names its current key.
  assert.equal(calls.emails[0].payload.licenseKey, "HW-NEWK-0002");
});

test("a top-up whose Stripe customer is billed to two users is held, not guessed", async () => {
  behaviour.byEmail.set("a@example.com", [
    accountKeyRow({ id: "row_a", key: "HW-A-0001", userId: "user_a", stripeCustomerId: "cus_shared" }),
  ]);
  behaviour.byEmail.set("b@example.com", [
    accountKeyRow({ id: "row_b", key: "HW-B-0001", userId: "user_b", stripeCustomerId: "cus_shared" }),
  ]);

  await handleCreditPurchase(
    checkoutSession({
      customer: "cus_shared",
      metadata: { license_key: "HW-ROTATED-02", credit_amount: "500" },
    }),
    "evt_ambiguous",
  );

  assert.equal(calls.heldForReview.length, 1);
  assert.equal(calls.heldForReview[0].reason, "account_not_found");
  assert.equal(calls.heldForReview[0].keyHint, "HW-ROTA…");
  assert.deepEqual(calls.grantCreditsForStripeEvent, []);
});

test("an account_key_id that is not an RFC uuid is never looked up", async () => {
  behaviour.byEmail.set("owner@example.com", [
    accountKeyRow({ key: "HW-OWNED-0003", email: "owner@example.com", userId: "user_9" }),
  ]);

  await handleCreditPurchase(
    checkoutSession({
      metadata: { license_key: "HW-OWNED-0003", account_key_id: "5f0c6a52-6c44-4f7e-9a39-0d3c1b8a9e2", credit_amount: "500" },
    }),
    "evt_short_uuid",
  );

  assert.deepEqual(calls.findAccountById, []);
  assert.equal(calls.grantCreditsForStripeEvent.length, 1);
});

test("a top-up against a revoked license key is held for a person, not silently granted", async () => {
  behaviour.byEmail.set("owner@example.com", [
    accountKeyRow({ key: "HW-DEAD-0001", email: "owner@example.com", status: "revoked" }),
  ]);

  await handleCreditPurchase(
    checkoutSession({ metadata: { license_key: "HW-DEAD-0001", credit_amount: "500" } }),
    "evt_1",
  );

  assert.equal(calls.heldForReview.length, 1);
  assert.equal(calls.heldForReview[0].reason, "revoked");
  assert.equal(calls.heldForReview[0].keyHint, "HW-D…");

  assert.deepEqual(calls.grantCreditsForStripeEvent, []);
  assert.deepEqual(calls.emails, []);
});

test("a redelivered top-up does not email a second receipt", async () => {
  behaviour.byEmail.set("owner@example.com", [
    accountKeyRow({ key: "HW-OWNED-0001", email: "owner@example.com" }),
  ]);
  behaviour.grantForEventResult = "duplicate";

  await handleCreditPurchase(
    checkoutSession({ metadata: { license_key: "HW-OWNED-0001", credit_amount: "500" } }),
    "evt_1",
  );

  assert.equal(calls.grantCreditsForStripeEvent.length, 1);
  assert.deepEqual(calls.emails, []);
  assert.deepEqual(calls.getCreditBalance, []);
});

// ---------------------------------------------------------------------------
// handleCreditPurchase — mint path (no metadata.license_key)
// ---------------------------------------------------------------------------

test("a guest credit purchase mints a key, grants the credits and sends the mint email", async () => {
  behaviour.generatedKeys = ["HW-MINT-0001"];

  await handleCreditPurchase(
    checkoutSession({ metadata: { credit_amount: "1500" } }),
    "evt_mint",
  );

  assert.equal(calls.insertAccountKey.length, 1);
  assert.equal(calls.insertAccountKey[0].key, "HW-MINT-0001");
  assert.equal(calls.insertAccountKey[0].email, "buyer@example.com");
  assert.deepEqual(calls.grantCreditsForStripeEvent, [
    {
      eventId: "evt_mint",
      eventType: "checkout.session.completed",
      stripeObjectId: "cs_1",
      userId: "user_1",
      creditAmount: 1_500,
      topUpReceipt: false,
      sourceType: "stripe_credit_pack",
      sourceId: "cs_1",
    },
  ]);
  assert.equal(calls.emails.length, 1);
  assert.equal(calls.emails[0].kind, "mint");
  assert.equal(calls.emails[0].payload.licenseKey, "HW-MINT-0001");
  // Threaded through as the session gave it (RFC 5321 local parts are case-sensitive).
  assert.deepEqual(calls.getOrCreateUser.map((call) => call.email), ["Buyer@Example.com "]);
  assert.equal(calls.emails[0].payload.customerEmail, "Buyer@Example.com ");
});

test("a 100%-off credit checkout (no_payment_required) mints a key and grants the credits (#2055)", async () => {
  behaviour.generatedKeys = ["HW-FREE-0001"];

  await handleCreditPurchase(
    checkoutSession({
      id: "cs_free",
      payment_status: "no_payment_required",
      metadata: { credit_amount: "5000" },
    }),
    "evt_free",
  );

  assert.equal(calls.grantCreditsForStripeEvent.length, 1);
  assert.equal(calls.grantCreditsForStripeEvent[0].creditAmount, 5_000);
  assert.equal(calls.grantCreditsForStripeEvent[0].sourceId, "cs_free");
  assert.equal(calls.emails.length, 1);
  assert.equal(calls.emails[0].kind, "mint");
  assert.equal(calls.emails[0].payload.licenseKey, "HW-FREE-0001");
});

test("a guest credit purchase pools into the buyer's existing granted key", async () => {
  behaviour.byEmail.set("buyer@example.com", [
    accountKeyRow({
      key: "HW-LIVE-0002",
      userId: "user_live",
      status: "granted",
      stripeSessionId: "cs_earlier",
    }),
  ]);
  behaviour.creditBalance = 9_000;

  await handleCreditPurchase(checkoutSession({ metadata: { credit_amount: "600" } }), "evt_1");

  // Pooling must not mint a second key with a split balance.
  assert.deepEqual(calls.insertAccountKey, []);
  assert.equal(calls.generateLicenseKey, 0);
  assert.equal(calls.grantCreditsForStripeEvent[0].userId, "user_live");
  assert.equal(calls.emails.length, 1);
  assert.equal(calls.emails[0].kind, "topup");
  assert.equal(calls.emails[0].payload.licenseKey, "HW-LIVE-0002");
  assert.equal(calls.emails[0].payload.newBalance, 9_000);
});

test("pooling skips a revoked key and takes the granted one listed after it", async () => {
  behaviour.byEmail.set("buyer@example.com", [
    accountKeyRow({ key: "HW-DEAD-0001", userId: "user_dead", status: "revoked" }),
    accountKeyRow({ key: "HW-LIVE-0002", userId: "user_live", status: "granted" }),
  ]);

  await handleCreditPurchase(checkoutSession({ metadata: { credit_amount: "600" } }), "evt_1");

  assert.equal(calls.grantCreditsForStripeEvent[0].userId, "user_live");
  assert.equal(calls.emails[0].payload.licenseKey, "HW-LIVE-0002");
});

test("a buyer whose only key is revoked gets a freshly minted key", async () => {
  behaviour.byEmail.set("buyer@example.com", [
    accountKeyRow({ key: "HW-DEAD-0001", userId: "user_dead", status: "revoked" }),
  ]);
  behaviour.generatedKeys = ["HW-MINT-0003"];

  await handleCreditPurchase(checkoutSession({ metadata: { credit_amount: "600" } }), "evt_1");

  assert.equal(calls.insertAccountKey.length, 1);
  assert.equal(calls.insertAccountKey[0].key, "HW-MINT-0003");
  assert.equal(calls.emails[0].kind, "mint");
});

test("a key minted earlier by email but with no stripe session id gets a top-up receipt", async () => {
  behaviour.byEmail.set("buyer@example.com", [
    accountKeyRow({ key: "HW-POLAR-0001", userId: "user_polar", stripeSessionId: null }),
  ]);

  await handleCreditPurchase(checkoutSession({ metadata: { credit_amount: "600" } }), "evt_1");

  assert.equal(calls.emails.length, 1);
  assert.equal(calls.emails[0].kind, "topup");
  assert.equal(calls.emails[0].payload.licenseKey, "HW-POLAR-0001");
});

test("a concurrent delivery that finds this session's new key by email still sends the mint email (#2947)", async () => {
  // The session lookup ran before the other delivery inserted the key, the
  // email lookup after: the row it pools into was minted by THIS session.
  behaviour.byEmail.set("buyer@example.com", [
    accountKeyRow({ key: "HW-MINT-0009", userId: "user_9", stripeSessionId: "cs_1" }),
  ]);

  await handleCreditPurchase(checkoutSession({ metadata: { credit_amount: "600" } }), "evt_1");

  assert.deepEqual(calls.insertAccountKey, []);
  assert.equal(calls.grantCreditsForStripeEvent[0].userId, "user_9");
  assert.equal(calls.emails.length, 1);
  assert.equal(calls.emails[0].kind, "mint");
  assert.equal(calls.emails[0].payload.licenseKey, "HW-MINT-0009");
});

test("a redelivered mint reuses the session's key and sends no second email", async () => {
  behaviour.bySession.set("cs_1", accountKeyRow({ key: "HW-MINT-0001", userId: "user_5" }));
  behaviour.grantForEventResult = "duplicate";

  await handleCreditPurchase(checkoutSession({ metadata: { credit_amount: "600" } }), "evt_1");

  assert.deepEqual(calls.insertAccountKey, []);
  assert.deepEqual(calls.getAccountKeysByEmail, []);
  assert.equal(calls.grantCreditsForStripeEvent[0].userId, "user_5");
  assert.deepEqual(calls.emails, []);
});

test("a guest credit purchase with no customer email is rejected", async () => {
  await assert.rejects(
    handleCreditPurchase(
      checkoutSession({
        customer_details: { email: null, name: null },
        metadata: { credit_amount: "600" },
      }),
      "evt_1",
    ),
    { message: "No customer email in credit checkout session" },
  );

  assert.deepEqual(calls.grantCreditsForStripeEvent, []);
});

test("a mint whose insert loses the 23505 race falls back to the row the winner wrote", async () => {
  behaviour.insertError = Object.assign(new Error("duplicate key"), {
    code: "23505",
    constraint: SESSION_INDEX,
  });
  let sessionLookups = 0;
  const winner = accountKeyRow({ key: "HW-WINNER-0001", userId: "user_winner" });
  behaviour.bySession = {
    get: () => (sessionLookups++ === 0 ? undefined : winner),
  } as unknown as Map<string, ReturnType<typeof accountKeyRow>>;

  await handleCreditPurchase(checkoutSession({ metadata: { credit_amount: "600" } }), "evt_1");

  assert.equal(calls.grantCreditsForStripeEvent[0].userId, "user_winner");
  assert.equal(calls.emails[0].payload.licenseKey, "HW-WINNER-0001");
});

test("a mint that cannot resolve a license after the 23505 race fails loudly", async () => {
  behaviour.insertError = Object.assign(new Error("duplicate key"), {
    code: "23505",
    constraint: SESSION_INDEX,
  });

  await assert.rejects(
    handleCreditPurchase(checkoutSession({ metadata: { credit_amount: "600" } }), "evt_1"),
    { message: "Failed to resolve minted license for session cs_1" },
  );

  assert.deepEqual(calls.grantCreditsForStripeEvent, []);
});

test("a mint propagates a non-duplicate insert failure", async () => {
  behaviour.insertError = Object.assign(new Error("disk full"), { code: "53100" });

  await assert.rejects(
    handleCreditPurchase(checkoutSession({ metadata: { credit_amount: "600" } }), "evt_1"),
    { message: "disk full" },
  );

  assert.deepEqual(calls.grantCreditsForStripeEvent, []);
});

test("a mint gives up after 10 colliding keys", async () => {
  behaviour.generatedKeys = Array.from({ length: 12 }, (_unused, i) => `HW-DUP-${i}`);
  for (const key of behaviour.generatedKeys) behaviour.takenKeys.add(key);

  await assert.rejects(
    handleCreditPurchase(checkoutSession({ metadata: { credit_amount: "600" } }), "evt_1"),
    { message: "Failed to generate unique license key after max attempts" },
  );

  assert.equal(calls.generateLicenseKey, 10);
  assert.deepEqual(calls.insertAccountKey, []);
});

test("a mint reads the Stripe customer id out of an expanded customer object", async () => {
  await handleCreditPurchase(
    checkoutSession({ customer: { id: "cus_expanded" }, metadata: { credit_amount: "600" } }),
    "evt_1",
  );

  assert.equal(calls.insertAccountKey[0].stripeCustomerId, "cus_expanded");
});

test("a mint with no customer name falls back to the email local part", async () => {
  await handleCreditPurchase(
    checkoutSession({
      customer_details: { email: "solo@example.com", name: null },
      metadata: { credit_amount: "600" },
    }),
    "evt_1",
  );

  assert.equal(calls.emails[0].kind, "mint");
  assert.equal(calls.emails[0].payload.customerName, "solo");
});

test("a mint fails loudly when the user cannot be created", async () => {
  behaviour.user = null;

  await assert.rejects(
    handleCreditPurchase(checkoutSession({ metadata: { credit_amount: "600" } }), "evt_1"),
    // #717: the tag of "buyer@example.com", not the address.
    { message: "Failed to create user for 6a6c26195c36" },
  );

  // The tag is the same for any case or padding, so it cannot show that the raw
  // session address reached the user lookup untouched. This does.
  assert.deepEqual(
    calls.getOrCreateUser.map((call) => call.email),
    ["Buyer@Example.com "],
  );
  assert.deepEqual(calls.insertAccountKey, []);
});

// ---------------------------------------------------------------------------
// A receipt that the mail provider refuses must never undo a paid grant.
// ---------------------------------------------------------------------------

test("a failed top-up receipt does not fail the webhook", async () => {
  behaviour.byEmail.set("owner@example.com", [
    accountKeyRow({ key: "HW-OWNED-0001", email: "owner@example.com" }),
  ]);
  behaviour.emailSuccess = false;

  await handleCreditPurchase(
    checkoutSession({ metadata: { license_key: "HW-OWNED-0001", credit_amount: "500" } }),
    "evt_1",
  );

  assert.equal(calls.grantCreditsForStripeEvent.length, 1);
  assert.equal(calls.emails.length, 1);
});

test("a failed pooled receipt does not fail the webhook", async () => {
  behaviour.byEmail.set("buyer@example.com", [
    accountKeyRow({ key: "HW-LIVE-0002", userId: "user_live", stripeSessionId: "cs_earlier" }),
  ]);
  behaviour.emailSuccess = false;

  await handleCreditPurchase(checkoutSession({ metadata: { credit_amount: "600" } }), "evt_1");

  assert.equal(calls.grantCreditsForStripeEvent.length, 1);
  assert.equal(calls.emails[0].kind, "topup");
});

test("a failed mint email does not fail the webhook", async () => {
  behaviour.emailSuccess = false;

  await handleCreditPurchase(checkoutSession({ metadata: { credit_amount: "600" } }), "evt_1");

  assert.equal(calls.grantCreditsForStripeEvent.length, 1);
  assert.equal(calls.emails[0].kind, "mint");
});

// ---------------------------------------------------------------------------
// #717: no webhook log line carries the buyer's address
// ---------------------------------------------------------------------------

test("no webhook log line carries the buyer's address, on any purchase path", async () => {
  const from = logLines.length;

  // Mint, then a pool into the minted key, each with a refused email.
  behaviour.emailSuccess = false;
  await handleCreditPurchase(checkoutSession({ metadata: { credit_amount: "600" } }), "evt_1");
  resetHarness();
  behaviour.byEmail.set("buyer@example.com", [accountKeyRow({ key: "HW-LIVE-0002" })]);
  behaviour.emailSuccess = false;
  await handleCreditPurchase(
    checkoutSession({ id: "cs_2", metadata: { credit_amount: "600" } }),
    "evt_2",
  );

  const lines = logLines.slice(from);
  assert.ok(lines.length > 0, "the handlers logged");
  assert.deepEqual(
    lines.filter((line) => /buyer@example\.com/i.test(line)),
    [],
  );
  // Positive control: the lines that used to carry the address carry its tag.
  assert.ok(lines.some((line) => line.includes("Processing credit purchase by 6a6c26195c36")));
});

// ---------------------------------------------------------------------------
// handleChargeRefunded
// ---------------------------------------------------------------------------

test("a charge with no payment intent is skipped before Stripe is queried", async () => {
  await handleChargeRefunded(charge({ payment_intent: null }));

  assert.deepEqual(calls.stripeSessionQueries, []);
  assert.deepEqual(calls.refundCreditGrant, []);
});

test("a charge with an expanded payment intent is traced by its id", async () => {
  await handleChargeRefunded(charge({ payment_intent: { id: "pi_expanded" } }));

  assert.deepEqual(calls.stripeSessionQueries, [
    { payment_intent: "pi_expanded", limit: 1 },
  ]);
});

test("a charge with no matching checkout session is skipped", async () => {
  await handleChargeRefunded(charge());

  assert.equal(calls.stripeSessionQueries.length, 1);
  assert.deepEqual(calls.refundCreditGrant, []);
});

test("a refund for an unknown purchase type touches nothing", async () => {
  behaviour.stripeSessions = [{ id: "cs_1", metadata: { purchase_type: "merch" } }];

  await handleChargeRefunded(charge());

  assert.deepEqual(calls.refundCreditGrant, []);
  assert.deepEqual(calls.findAccountByStripeSession, []);
});

test("a full refund on a retired license purchase touches nothing (#793)", async () => {
  // The licence branch, its key revocation and its license_bundle clawback are
  // gone. A "license" session now takes the unknown-type path.
  behaviour.stripeSessions = [{ id: "cs_1", metadata: { purchase_type: "license" } }];
  behaviour.bySession.set(
    "cs_1",
    accountKeyRow({ id: "row_7", userId: "user_7", status: "granted" }),
  );

  await handleChargeRefunded(charge());

  assert.deepEqual(calls.refundCreditGrant, []);
  assert.deepEqual(calls.findAccountByStripeSession, []);
});

// Credit refunds (#1351): a refund of any size removes credits at the price
// the buyer paid, tax and the non-refundable fee excluded, promo applied.

/** A credit-pack Checkout Session as Stripe returns it from sessions.list. */
function creditSession(o: {
  id?: string;
  credits: number;
  feeCents?: number;
  amountTotal: number;
  amountTax?: number;
  amountDiscount?: number;
  licenseKey?: string;
}) {
  return {
    id: o.id ?? "cs_1",
    amount_total: o.amountTotal,
    total_details: {
      amount_discount: o.amountDiscount ?? 0,
      amount_shipping: 0,
      amount_tax: o.amountTax ?? 0,
    },
    metadata: {
      purchase_type: "credits",
      credit_amount: String(o.credits),
      ...(o.feeCents === undefined ? {} : { fee_cents: String(o.feeCents) }),
      ...(o.licenseKey ? { license_key: o.licenseKey } : {}),
    },
  };
}

/** The total each refundCreditGrant call asked the ledger to reach. */
const refundedTotals = () =>
  calls.refundCreditGrant.map((c) => c.refundedCreditsTotal);

test("a $4.50 refund of a $5.30 pack of 5,000 credits removes 4,500 credits from that pack", async () => {
  // $5.00 of credits + $0.30 fee. The buyer used 500 credits; support refunds
  // the unused $4.50. The old rule skipped this (450 < 500 credit portion).
  behaviour.stripeSessions = [creditSession({ credits: 5000, feeCents: 30, amountTotal: 530 })];

  await handleChargeRefunded(charge({ amount: 530, amount_refunded: 450 }));

  assert.deepEqual(calls.refundCreditGrant, [
    { sourceType: "stripe_credit_pack", sourceId: "cs_1", refundedCreditsTotal: 4500 },
  ]);
});

test("refunding the whole credit value, or the whole charge with the fee, removes the whole pack and no more", async () => {
  behaviour.stripeSessions = [creditSession({ credits: 5000, feeCents: 30, amountTotal: 530 })];

  await handleChargeRefunded(charge({ amount: 530, amount_refunded: 500 }));
  await handleChargeRefunded(charge({ amount: 530, amount_refunded: 530 }));

  assert.deepEqual(refundedTotals(), [5000, 5000]);
});

test("a promo-code purchase is refunded at the discounted price paid", async () => {
  // Ray's example: 5,000 credits bought for $4.00 with a 20% promo ($5.00 -> $4.00,
  // fee $0.30 -> $0.24, charged $4.24). $2.00 refunded -> 2,500 credits.
  behaviour.stripeSessions = [
    creditSession({ credits: 5000, feeCents: 30, amountTotal: 424, amountDiscount: 106 }),
  ];

  await handleChargeRefunded(charge({ amount: 424, amount_refunded: 200 }));
  // The whole $4.00 paid for credits is the whole pack, never more.
  await handleChargeRefunded(charge({ amount: 424, amount_refunded: 400 }));

  assert.deepEqual(refundedTotals(), [2500, 5000]);
});

test("a tax-exclusive charge excludes the tax: the credit value plus its tax refunds the whole pack", async () => {
  // $5.00 credits + $0.30 fee + 10% tax ($0.53) = $5.83. The old rule needed
  // 583 - 30 = 553 refunded, so refunding $5.00 + its $0.50 tax was skipped.
  behaviour.stripeSessions = [
    creditSession({ credits: 5000, feeCents: 30, amountTotal: 583, amountTax: 53 }),
  ];

  await handleChargeRefunded(charge({ amount: 583, amount_refunded: 550 }));
  // $4.50 of credit value plus its $0.45 tax.
  await handleChargeRefunded(charge({ amount: 583, amount_refunded: 495 }));

  assert.deepEqual(refundedTotals(), [5000, 4500]);
});

test("a tax-inclusive charge excludes the tax inside the price", async () => {
  // Prices include tax: $5.30 charged, $0.48 of it is tax.
  behaviour.stripeSessions = [
    creditSession({ credits: 5000, feeCents: 30, amountTotal: 530, amountTax: 48 }),
  ];

  await handleChargeRefunded(charge({ amount: 530, amount_refunded: 450 }));

  assert.deepEqual(refundedTotals(), [4500]);
});

test("a second partial refund passes the cumulative total, so the ledger removes only the new part", async () => {
  behaviour.stripeSessions = [creditSession({ credits: 10000, feeCents: 60, amountTotal: 1060 })];

  // Stripe's amount_refunded is cumulative: $3.00, then $5.00 more.
  await handleChargeRefunded(charge({ amount: 1060, amount_refunded: 300 }));
  await handleChargeRefunded(charge({ amount: 1060, amount_refunded: 800 }));

  assert.deepEqual(refundedTotals(), [3000, 8000]);
});

test("a credit refund with no fee_cents metadata treats the whole charge as credit value", async () => {
  behaviour.stripeSessions = [creditSession({ credits: 1000, amountTotal: 100 })];

  await handleChargeRefunded(charge({ amount: 100, amount_refunded: 45 }));

  assert.deepEqual(refundedTotals(), [450]);
});

test("a session with no totals falls back to the charge amount", async () => {
  behaviour.stripeSessions = [
    { id: "cs_1", metadata: { purchase_type: "credits", fee_cents: "30", credit_amount: "5000" } },
  ];

  await handleChargeRefunded(charge({ amount: 530, amount_refunded: 450 }));

  assert.deepEqual(refundedTotals(), [4500]);
});

test("a refund worth no credits does not touch the ledger", async () => {
  behaviour.stripeSessions = [creditSession({ credits: 5000, feeCents: 30, amountTotal: 530 })];

  await handleChargeRefunded(charge({ amount: 530, amount_refunded: 0 }));

  assert.deepEqual(calls.refundCreditGrant, []);
});

test("a credit refund with unusable credit_amount metadata does not touch the ledger", async () => {
  behaviour.stripeSessions = [
    { id: "cs_1", metadata: { purchase_type: "credits", fee_cents: "0" } },
  ];

  await handleChargeRefunded(charge());

  assert.deepEqual(calls.refundCreditGrant, []);
});

test("a redelivered credit refund does not deduct twice", async () => {
  behaviour.stripeSessions = [
    creditSession({ credits: 1000, feeCents: 0, amountTotal: 1000, licenseKey: "HW-OWNED-0001" }),
  ];
  behaviour.refundResult = { status: "duplicate", refundedAmount: 0, removedAmount: 0 };

  await handleChargeRefunded(charge());

  assert.equal(calls.refundCreditGrant.length, 1);
});

// #1798: a refund that beats its mint must be retried, not acknowledged.
test("a credit refund with no grant yet rejects so Stripe retries it", async () => {
  behaviour.stripeSessions = [creditSession({ credits: 5000, feeCents: 0, amountTotal: 500 })];
  behaviour.refundResult = { status: "not_found", refundedAmount: 0, removedAmount: 0 };
  const from = logLines.length;

  await assert.rejects(
    handleChargeRefunded(charge({ id: "ch_early", amount: 500, amount_refunded: 500 })),
    (err: Error) => err.message.includes("ch_early") && err.message.includes("cs_1")
  );
  assert.equal(calls.refundCreditGrant.length, 1);
  assert.deepEqual(
    logLines.slice(from).filter((line) => line.includes("already processed")),
    []
  );
});

test("a refund worth more than the pack has left logs the shortfall", async () => {
  behaviour.stripeSessions = [creditSession({ credits: 5000, feeCents: 30, amountTotal: 530 })];
  behaviour.refundResult = { status: "processed", refundedAmount: 4500, removedAmount: 1200 };
  const from = logLines.length;

  await handleChargeRefunded(charge({ id: "ch_short", amount: 530, amount_refunded: 450 }));

  const warnings = logLines.slice(from).filter((line) => line.startsWith("warn "));
  assert.equal(warnings.length, 1, warnings.join("\n"));
  assert.ok(warnings[0].includes("ch_short") && warnings[0].includes("3300"), warnings[0]);
});

test("a refund the pack fully covers logs no shortfall", async () => {
  behaviour.stripeSessions = [creditSession({ credits: 5000, feeCents: 30, amountTotal: 530 })];
  behaviour.refundResult = { status: "processed", refundedAmount: 4500, removedAmount: 4500 };
  const from = logLines.length;

  await handleChargeRefunded(charge({ amount: 530, amount_refunded: 450 }));

  assert.deepEqual(logLines.slice(from).filter((line) => line.startsWith("warn ")), []);
});

// ---------------------------------------------------------------------------
// #1039: a REAL drizzle error — 23505 lives on .cause, params hold the secrets
// ---------------------------------------------------------------------------

test("a mint whose insert fails with drizzle's 23505 falls back to the winner's row", async () => {
  behaviour.insertError = leakyDbError("23505");
  let sessionLookups = 0;
  const winner = accountKeyRow({ key: "HW-WINNER-0002", userId: "user_winner" });
  behaviour.bySession = {
    get: () => (sessionLookups++ === 0 ? undefined : winner),
  } as unknown as Map<string, ReturnType<typeof accountKeyRow>>;

  await handleCreditPurchase(checkoutSession({ metadata: { credit_amount: "600" } }), "evt_1");

  assert.equal(calls.grantCreditsForStripeEvent[0].userId, "user_winner");
});

// A 23505 is a duplicate delivery ONLY on the stripe_session_id index. On the
// key index (or with no constraint reported) it must rethrow the insert error
// itself, so the route answers 500 and Stripe retries, instead of falling back
// to a session re-read that could grant onto another delivery's row.
for (const [label, constraint] of [
  ["idx_account_keys_key", "idx_account_keys_key"],
  ["no reported constraint", null],
] as const) {
  test(`a mint whose insert hits 23505 on ${label} throws, not the winner fallback`, async () => {
    const err = leakyDbError("23505", constraint);
    behaviour.insertError = err;
    // The winner's row IS findable on a second lookup, so a wrong duplicate
    // path would succeed here instead of throwing.
    let sessionLookups = 0;
    const winner = accountKeyRow({ key: "HW-WINNER-0003", userId: "user_winner" });
    behaviour.bySession = {
      get: () => (sessionLookups++ === 0 ? undefined : winner),
    } as unknown as Map<string, ReturnType<typeof accountKeyRow>>;

    await assert.rejects(
      handleCreditPurchase(checkoutSession({ metadata: { credit_amount: "600" } }), "evt_1"),
      (thrown) => thrown === err,
    );

    assert.equal(sessionLookups, 1, "no fallback lookup after the insert");
    assert.deepEqual(calls.grantCreditsForStripeEvent, []);
    assert.deepEqual(calls.emails, []);
  });
}

test("no webhook log line carries a drizzle error's bound email or licence key", async () => {
  const from = logLines.length;

  behaviour.insertError = leakyDbError("22P02");
  await assert.rejects(
    handleCreditPurchase(checkoutSession({ metadata: { credit_amount: "600" } }), "evt_1"),
  );

  const errors = logLines.slice(from).filter((line) => line.startsWith("error "));
  assert.equal(errors.length, 1, errors.join("\n"));
  assert.deepEqual(leakyLines(logLines.slice(from)), []);
  assert.ok(errors.every((line) => line.includes("22P02")), "the SQLSTATE survives");
});

// ---------------------------------------------------------------------------
// handleDisputeClosed (#2482)
// ---------------------------------------------------------------------------

const handleDisputeClosed: Webhook["handleDisputeClosed"] = (...args) =>
  webhook.handleDisputeClosed(...args);

function dispute(overrides: Record<string, unknown> = {}): Stripe.Dispute {
  return {
    id: "dp_1",
    object: "dispute",
    charge: "ch_1",
    status: "lost",
    amount: 530,
    ...overrides,
  } as unknown as Stripe.Dispute;
}

test("a dispute that is not lost never queries Stripe or the ledger", async () => {
  for (const status of ["won", "warning_closed", "needs_response", "under_review"]) {
    await handleDisputeClosed(dispute({ status }));
  }

  assert.deepEqual(calls.stripeChargeRetrievals, []);
  assert.deepEqual(calls.stripeSessionQueries, []);
  assert.deepEqual(calls.refundCreditGrant, []);
});

test("a lost dispute fetches its charge and reverses the disputed pack", async () => {
  behaviour.stripeCharges.set("ch_1", charge({ amount: 530, amount_refunded: 0 }));
  behaviour.stripeSessions = [creditSession({ credits: 5000, feeCents: 30, amountTotal: 530 })];

  await handleDisputeClosed(dispute({ amount: 530 }));

  assert.deepEqual(calls.stripeChargeRetrievals, ["ch_1"]);
  assert.deepEqual(calls.stripeSessionQueries, [{ payment_intent: "pi_1", limit: 1 }]);
  assert.deepEqual(calls.refundCreditGrant, [
    { sourceType: "stripe_credit_pack", sourceId: "cs_1", refundedCreditsTotal: 5000 },
  ]);
});

test("a lost dispute adds to what was refunded before it, capped at the charge", async () => {
  behaviour.stripeSessions = [creditSession({ credits: 5000, feeCents: 30, amountTotal: 530 })];

  // $2.00 refunded, then the remaining $3.30 lost: the whole pack.
  await handleDisputeClosed(
    dispute({ amount: 330, charge: charge({ amount: 530, amount_refunded: 200 }) }),
  );
  // A dispute that overlaps a refund never counts more than the charge.
  await handleDisputeClosed(
    dispute({ amount: 530, charge: charge({ amount: 530, amount_refunded: 200 }) }),
  );
  // A partial lost dispute of $2.00 on an unrefunded charge.
  await handleDisputeClosed(
    dispute({ amount: 200, charge: charge({ amount: 530, amount_refunded: 0 }) }),
  );

  assert.deepEqual(calls.stripeChargeRetrievals, [], "an expanded charge is used as is");
  assert.deepEqual(refundedTotals(), [5000, 5000, 2000]);
});

test("a refund on a disputed charge counts the charge's lost disputes, not its open or won ones", async () => {
  behaviour.stripeSessions = [creditSession({ credits: 5000, feeCents: 30, amountTotal: 530 })];
  behaviour.stripeDisputes = [
    { id: "dp_lost", status: "lost", amount: 300 },
    { id: "dp_won", status: "won", amount: 100 },
    { id: "dp_open", status: "needs_response", amount: 100 },
  ];

  await handleChargeRefunded(charge({ id: "ch_d", amount: 530, amount_refunded: 100, disputed: true }));

  assert.deepEqual(calls.stripeDisputeQueries, [{ charge: "ch_d", limit: 100 }]);
  assert.deepEqual(refundedTotals(), [4000]);
});

test("a refund on an undisputed charge never lists disputes", async () => {
  behaviour.stripeSessions = [creditSession({ credits: 5000, feeCents: 30, amountTotal: 530 })];

  await handleChargeRefunded(charge({ amount: 530, amount_refunded: 450, disputed: false }));

  assert.deepEqual(calls.stripeDisputeQueries, []);
  assert.deepEqual(refundedTotals(), [4500]);
});

test("a lost dispute does not count itself twice when the list already shows it", async () => {
  behaviour.stripeSessions = [creditSession({ credits: 5000, feeCents: 30, amountTotal: 530 })];
  behaviour.stripeDisputes = [
    { id: "dp_other", status: "lost", amount: 100 },
    { id: "dp_1", status: "lost", amount: 200 },
  ];

  await handleDisputeClosed(
    dispute({ id: "dp_1", amount: 200, charge: charge({ amount: 530, amount_refunded: 0, disputed: true }) }),
  );

  assert.deepEqual(refundedTotals(), [3000]);
});

test("a lost dispute whose grant is not minted yet rejects so Stripe retries it", async () => {
  behaviour.stripeSessions = [creditSession({ credits: 5000, feeCents: 0, amountTotal: 500 })];
  behaviour.refundResult = { status: "not_found", refundedAmount: 0, removedAmount: 0 };

  await assert.rejects(
    handleDisputeClosed(
      dispute({ amount: 500, charge: charge({ id: "ch_early", amount: 500, amount_refunded: 0 }) }),
    ),
    (err: Error) => err.message.includes("ch_early"),
  );
});
