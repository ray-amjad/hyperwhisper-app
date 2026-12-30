/**
 * #3020: a top-up that is paid after its key stopped working, or whose account
 * is gone. Through the REAL route, webhook service, email service and database
 * layer (`credit-ledger-harness.ts`, Postgres or D1); only the Stripe client,
 * the email provider and Sentry's transport are stand-ins.
 *
 * The payment is saved once, an admin is told once, Stripe gets a 200, and
 * nothing is granted or refunded. What a person does next, a refund in Stripe
 * or an admin grant, still works.
 */
import assert from "node:assert/strict";
import { after, before, beforeEach, describe, test } from "node:test";

import * as Sentry from "@sentry/cloudflare";
import { eq } from "drizzle-orm";

import {
  db,
  grantsBySource,
  loadDbLayer,
  resetDatabase,
  seedUser,
} from "./credit-ledger-harness";
import { consoleSilencer, moduleMock, moduleUrl } from "./module-mock";
import * as schema from "../src/db/schema";
import { initServerErrorTracking } from "../sentry.server.config";

process.env.SKIP_ENV_VALIDATION = "1";

interface Mail {
  to: string;
  subject: string;
  html: string;
  text: string;
}

const ADMIN = "admin@example.test";
const KEY = "HW-AAAA-BBBB-CCCC-DDDD";
const SESSION = "cs_test_review";
const OWNER = "buyer@example.test";
/** The address typed at the checkout. */
const PAYER = "payer@example.test";
const mails: Mail[] = [];
const sentryMessages: string[] = [];
let mailFails = false;
let event: Record<string, unknown>;

moduleMock.module(moduleUrl("../lib/clients/stripe.ts"), {
  namedExports: {
    stripe: {
      webhooks: { constructEventAsync: async () => event },
      checkout: {
        sessions: { list: async () => ({ data: [checkoutSession()] }) },
      },
    },
  },
});
moduleMock.module(moduleUrl("../src/env/server.mjs"), {
  namedExports: { env: { STRIPE_WEBHOOK_SECRET: "stand-in" } },
});
moduleMock.module(moduleUrl("../lib/clients/email.ts"), {
  namedExports: {
    DEFAULT_FROM_EMAIL: "HyperWhisper <support@hyperwhisper.com>",
    sendEmail: async (mail: Mail) => {
      if (mailFails) {
        return { data: null, error: { code: "E_DOWN", message: "refused" } };
      }
      mails.push(mail);

      return { data: { id: "msg_1" }, error: null };
    },
  },
});
let L: Awaited<ReturnType<typeof loadDbLayer>>;
let POST: (request: Request) => Promise<Response>;
let keyId = "";
/** When the checkout was opened, in Stripe's seconds. */
const BEFORE_HOLDS = 1_798_000_000;
const AFTER_HOLDS = 1_798_600_000;
let created = BEFORE_HOLDS;
const logLines: string[] = [];
const logging = consoleSilencer(["log", "warn", "error"], logLines);

before(async () => {
  // The real SDK and its scrubbing; only what it would send is caught.
  process.env.SENTRY_DSN = "https://publickey@o0.ingest.sentry.io/0";
  initServerErrorTracking({
    transport: (options) =>
      Sentry.createTransport(options, async ({ body }) => {
        const message = /"message":"([^"]*)"/.exec(String(body))?.[1];

        if (message) sentryMessages.push(message);

        return { statusCode: 200 };
      }),
  });
  L = await loadDbLayer();
  ({ POST } = await import("../src/server/http/api/webhooks/stripe/route"));
});

beforeEach(async () => {
  await resetDatabase();
  await seedUser("buyer");
  await seedUser("boss");
  await db
    .update(schema.user)
    .set({ role: "admin", email: ADMIN })
    .where(eq(schema.user.id, "boss"));
  const row = await L.insertAccountKey({
    key: KEY,
    email: "buyer@example.test",
    userId: "buyer",
  });

  keyId = row!.id;
  mails.length = 0;
  sentryMessages.length = 0;
  logLines.length = 0;
  mailFails = false;
  created = BEFORE_HOLDS;
  logging.silence();
});

after(async () => {
  logging.restore();
  await Sentry.close(2_000);
  delete process.env.SENTRY_DSN;
});

function checkoutSession(metadata: Record<string, string> = {}) {
  return {
    customer_details: { email: PAYER },
    id: SESSION,
    created,
    payment_status: "paid",
    payment_intent: "pi_review",
    amount_total: 1060,
    currency: "usd",
    total_details: { amount_tax: 0 },
    metadata: {
      purchase_type: "credits",
      credit_amount: "10000",
      fee_cents: "60",
      license_key: "HW-AAAA…",
      account_key_id: keyId,
      ...metadata,
    },
  };
}

function send(next: Record<string, unknown>): Promise<Response> {
  event = next;

  return POST(
    new Request("https://hyperwhisper.test/api/webhooks/stripe", {
      method: "POST",
      headers: { "stripe-signature": "t=1" },
      body: "{}",
    }),
  );
}

const pay = (metadata?: Record<string, string>) =>
  send({
    id: "evt_paid",
    type: "checkout.session.completed",
    data: { object: checkoutSession(metadata) },
  });

const refund = () =>
  send({
    id: "evt_refund",
    type: "charge.refunded",
    data: {
      object: {
        id: "ch_1",
        amount: 1060,
        amount_refunded: 1060,
        payment_intent: "pi_review",
      },
    },
  });

const setStatus = (status: string) =>
  db
    .update(schema.accountKeys)
    .set({ status })
    .where(eq(schema.accountKeys.id, keyId));

/** The customer's address is in the email only. */
function assertNoAddress() {
  const written = [...logLines, ...sentryMessages].join("\n");

  for (const address of [OWNER, PAYER]) {
    assert.ok(!written.includes(address), address);
  }
}

const reviews = () => db.select().from(schema.stripePaymentReviews);
const grants = async () => Array.from((await grantsBySource("buyer")).values());

describe("a paid top-up with no working account", () => {
  test("a revoked key: saved once, an admin told once, 200, nothing granted", async () => {
    await setStatus("revoked");

    for (let delivery = 0; delivery < 3; delivery++) {
      assert.equal((await pay()).status, 200);
    }

    const [review, ...others] = await reviews();
    assert.deepEqual(others, []);
    const { createdAt, alertedAt, ...facts } = review;
    assert.ok(createdAt && alertedAt);
    assert.deepEqual(facts, {
      stripeSessionId: SESSION,
      reason: "revoked",
      amountTotal: 1060,
      currency: "usd",
      creditAmount: 10_000,
      accountKeyId: keyId,
      keyHint: "HW-AAAA…",
    });
    assert.deepEqual(await grants(), []);

    assert.equal(mails.length, 1);
    assert.equal(mails[0].to, ADMIN);
    for (const body of [mails[0].text, mails[0].html]) {
      for (const fact of [SESSION, "$10.60", "10,000", "revoked", "HW-AAAA…", OWNER]) {
        assert.ok(body.includes(fact), fact);
      }
      assert.ok(body.includes("dashboard.stripe.com/payments/pi_review"));
      assert.ok(body.includes("Credits only work once the customer has a working key"));
      assert.ok(!body.includes(KEY));
      assert.ok(!body.includes(PAYER));
    }
    assert.equal(
      logLines.filter((line) => line.includes("payment_needs_review")).length,
      1,
    );
    assertNoAddress();
    assert.ok(!logLines.join("\n").includes(KEY));
    assert.deepEqual(sentryMessages, []);
  });

  test("two deliveries at the same moment still make one row and one alert", async () => {
    await setStatus("revoked");
    const answers = await Promise.all([pay(), pay(), pay()]);

    assert.deepEqual(answers.map((r) => r.status), [200, 200, 200]);
    assert.equal((await reviews()).length, 1);
    assert.equal(mails.length, 1);
  });

  test("an account that is gone: saved with what the checkout carried", async () => {
    await db.delete(schema.accountKeys).where(eq(schema.accountKeys.id, keyId));

    // A checkout from before #2012 carries the whole key: only its start is kept.
    assert.equal((await pay({ license_key: KEY })).status, 200);

    const [review] = await reviews();
    assert.equal(review.reason, "account_not_found");
    assert.equal(review.keyHint, "HW-AAAA…");
    assert.match(mails[0].text, /no account was found/);
    assert.ok(mails[0].text.includes(`Customer: ${PAYER}`));
    assert.ok(mails[0].html.includes(PAYER));
    assertNoAddress();
    assert.ok(!(mails[0].text + logLines.join("\n")).includes(KEY));
  });

  test("a deleted key with a live sibling is still credited, and nothing is saved", async () => {
    await setStatus("deleted");
    await L.insertAccountKey({
      key: "HW-SIBL-BBBB-CCCC-DDDD",
      email: "buyer@example.test",
      userId: "buyer",
    });

    assert.equal((await pay()).status, 200);
    assert.equal((await grants())[0].original, 10_000);
    assert.deepEqual(await reviews(), []);
  });
});

describe("a repeated or late delivery", () => {
  for (const status of ["revoked", "deleted"]) {
    test(`credited, then the key is ${status}: a repeat saves nothing and tells nobody`, async () => {
      assert.equal((await pay()).status, 200);
      await setStatus(status);

      assert.equal((await pay()).status, 200);
      assert.deepEqual(await reviews(), []);
      assert.deepEqual(mails.filter((mail) => mail.to === ADMIN), []);
      assert.equal((await grants()).length, 1);
    });
  }

  test("credited, then the account row is gone: a repeat saves nothing", async () => {
    await pay();
    await db.delete(schema.accountKeys).where(eq(schema.accountKeys.id, keyId));

    assert.equal((await pay()).status, 200);
    assert.deepEqual(await reviews(), []);
  });

  for (const status of ["revoked", "deleted"]) {
    test(`a refund before the checkout event, with a ${status} key: Stripe asks again, and a new key keeps no refunded credits`, async () => {
      created = AFTER_HOLDS;
      await setStatus(status);
      assert.equal((await refund()).status, 500);

      await setStatus("granted");
      assert.equal((await pay()).status, 200);
      assert.equal(await L.getCreditBalance("buyer"), 10_000);

      assert.equal((await refund()).status, 200);
      assert.equal(await L.getCreditBalance("buyer"), 0);
    });
  }

  test("a refund before the checkout event is settled once the payment is held", async () => {
    created = AFTER_HOLDS;
    await setStatus("revoked");
    assert.equal((await refund()).status, 500);
    assert.equal((await pay()).status, 200);
    assert.equal((await refund()).status, 200);
    assert.equal((await reviews()).length, 1);
    assert.deepEqual(await grants(), []);
  });
});

describe("telling a person", () => {
  test("no email goes out: Sentry gets the facts, and Stripe still gets a 200", async () => {
    await setStatus("revoked");
    mailFails = true;

    assert.equal((await pay()).status, 200);
    assert.equal((await reviews())[0].alertedAt, null);
    assert.equal(sentryMessages.length, 1);
    assert.match(sentryMessages[0], new RegExp(`${SESSION}, 10000 credits, key HW-AAAA…, revoked`));
    assertNoAddress();
  });

  test("with no admin account, Sentry is told too", async () => {
    await setStatus("revoked");
    await db.update(schema.user).set({ role: "user" });

    assert.equal((await pay()).status, 200);
    assert.equal(sentryMessages.length, 1);
  });

  test("a delivery that died before the alert leaves it to a later one", async () => {
    await setStatus("revoked");
    await db.insert(schema.stripePaymentReviews).values({
      stripeSessionId: SESSION,
      reason: "revoked",
      creditAmount: 10_000,
      createdAt: new Date(Date.now() - 5 * 60_000),
    });

    assert.equal((await pay()).status, 200);
    assert.equal(mails.length, 1);
    assert.ok(mails[0].text.includes(`Customer: ${OWNER}`));
    assert.ok((await reviews())[0].alertedAt);
  });

  test("a payment that cannot be saved is a 500, so Stripe asks again", async () => {
    await setStatus("revoked");
    const real = db.insert;
    (db as { insert: unknown }).insert = () => {
      throw new Error("database is down");
    };
    try {
      assert.equal((await pay()).status, 500);
    } finally {
      (db as { insert: unknown }).insert = real;
    }
    assert.deepEqual(mails, []);
    assert.equal((await pay()).status, 200);
    assert.equal(mails.length, 1);
  });
});

describe("what a person does next", () => {
  test("a refund in Stripe is answered 200, even when the key works again", async () => {
    await setStatus("revoked");
    await pay();
    assert.equal((await refund()).status, 200);

    await setStatus("granted");
    assert.equal((await refund()).status, 200);
    assert.deepEqual(await grants(), []);
  });

  test("an admin grant works, and a late delivery does not add the credits again", async () => {
    await setStatus("revoked");
    await pay();
    await setStatus("granted");
    const byHand = await L.grantCreditLotToGrantedKey(
      { id: keyId },
      { amount: 10_000, sourceType: "admin_manual", sourceId: "by-hand" },
    );
    assert.equal(byHand.status, "processed");

    assert.equal((await pay()).status, 200);
    assert.equal((await grants()).length, 1);
    assert.equal(await L.getCreditBalance("buyer"), 10_000);
  });
});
