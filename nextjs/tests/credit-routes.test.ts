/**
 * The two credit REST endpoints, driven as HTTP.
 *
 * `POST /api/checkout/credits` is the money-in path: it prices the purchase
 * and hands Stripe the line items and the metadata the webhook later reads. A
 * wrong number here charges the wrong amount, and a wrong `license_key` in the
 * metadata grants the credits to the wrong wallet.
 *
 * `GET/POST /api/license/credits` is the money-out path: HyperWhisper Cloud
 * reads the balance here and deducts against it on every transcription. A
 * missed status gate lets a revoked key keep spending. The POST accepts
 * HyperWhisper Cloud only (#2021).
 *
 * So the tests below assert what a caller actually reads — the status, the
 * reply body, and the exact arguments the route handed Stripe and the database
 * — not that a mock was called. Collaborators are replaced at the module
 * boundary in `credit-routes-harness.ts`; the route modules are the real ones.
 */
import assert from "node:assert/strict";
import { after, afterEach, before, beforeEach, describe, test } from "node:test";

import { maskAccountKey } from "@/src/lib/account-key-fingerprint";
import { buyCreditsAndRedirect } from "@/src/lib/buy-credits";

import {
  accountKeyRow,
  behaviour,
  calls,
  chargeRequest,
  fakeEnv,
  getRequest,
  INTERNAL_SECRET,
  loadAccountCreditsRoute,
  loadCheckoutCreditsRoute,
  loadLicenseCreditsRoute,
  logLines,
  onlySessionCreate,
  postRequest,
  resetHarness,
  restoreRouteLogging,
  silenceRouteLogging,
  storeRow,
} from "./credit-routes-harness";
import { leakyDbError, leakyLines, SESSION_INDEX } from "./db-error-fixture";

const CHECKOUT_PATH = "/api/checkout/credits";
const CREDITS_PATH = "/api/license/credits";

/** A made-up key string. Only the fake database in the harness knows it. */
const GRANTED_KEY = "HW-TEST-0000-0001";
const SECOND_KEY = "HW-TEST-0000-0002";
const OTHER_USER_KEY = "HW-TEST-0000-0003";
/** A made-up HMAC key, set only inside the credit_pool_id tests. */
const POOL_SECRET = "test-only-credit-pool-secret-0123456789abcdef";
const realPoolSecret = process.env.CREDIT_POOL_ID_SECRET;

type JsonBody = Record<string, unknown>;

async function readJson(response: Response): Promise<JsonBody> {
  return (await response.json()) as JsonBody;
}

interface LineItem {
  price_data: {
    currency: string;
    unit_amount: number;
    product_data: { name: string; description: string; tax_code: string };
  };
  quantity: number;
}

function lineItems(session: Record<string, unknown>): LineItem[] {
  return session.line_items as LineItem[];
}

const realSiteUrl = process.env.NEXT_PUBLIC_SITE_URL;

before(() => {
  silenceRouteLogging();
});

after(() => {
  restoreRouteLogging();
});

beforeEach(() => {
  resetHarness();
  delete process.env.NEXT_PUBLIC_SITE_URL;
});

afterEach(() => {
  if (realSiteUrl === undefined) delete process.env.NEXT_PUBLIC_SITE_URL;
  else process.env.NEXT_PUBLIC_SITE_URL = realSiteUrl;
  if (realPoolSecret === undefined) delete process.env.CREDIT_POOL_ID_SECRET;
  else process.env.CREDIT_POOL_ID_SECRET = realPoolSecret;
});

describe("POST /api/checkout/credits — amount validation", () => {
  test("refuses a non-numeric amount before it reaches Stripe", async () => {
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(postRequest(CHECKOUT_PATH, { amount: "25" }));
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.error, "amount must be a finite number");
    assert.deepEqual(calls.sessionCreate, []);
  });

  test("refuses a fractional dollar amount", async () => {
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(postRequest(CHECKOUT_PATH, { amount: 5.5 }));
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.error, "amount must be a whole number of dollars");
    assert.deepEqual(calls.sessionCreate, []);
  });

  test("refuses an amount below the $5 floor", async () => {
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(postRequest(CHECKOUT_PATH, { amount: 4 }));
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.error, "amount must be between 5 and 500 dollars");
    assert.deepEqual(calls.sessionCreate, []);
  });

  test("refuses an amount above the $500 ceiling", async () => {
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(postRequest(CHECKOUT_PATH, { amount: 501 }));
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.error, "amount must be between 5 and 500 dollars");
    assert.deepEqual(calls.sessionCreate, []);
  });

  test("accepts both ends of the allowed range", async () => {
    const { POST } = await loadCheckoutCreditsRoute();

    for (const amount of [5, 500]) {
      resetHarness();
      const response = await POST(postRequest(CHECKOUT_PATH, { amount }));

      assert.equal(response.status, 200);
      assert.equal(
        onlySessionCreate().metadata &&
          (onlySessionCreate().metadata as Record<string, string>).credit_amount,
        (amount * 1000).toString(),
      );
    }
  });

  test("answers 400 when the body is not JSON at all", async () => {
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(postRequest(CHECKOUT_PATH, "not json"));
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.deepEqual(body, { error: "Invalid request body" });
    assert.deepEqual(calls.sessionCreate, []);
  });
});

describe("POST /api/checkout/credits — pricing", () => {
  test("prices credits at 1000 per dollar and the fee at 6%, as two line items", async () => {
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(postRequest(CHECKOUT_PATH, { amount: 25 }));
    const body = await readJson(response);
    const session = onlySessionCreate();
    const items = lineItems(session);

    assert.equal(response.status, 200);
    assert.equal(body.checkoutUrl, behaviour.sessionUrl);
    assert.equal(items.length, 2);

    // Credits line: $25 -> 2500 cents, and 25,000 credits.
    assert.equal(items[0].price_data.unit_amount, 2500);
    assert.equal(items[0].price_data.currency, "usd");
    assert.equal(items[0].price_data.product_data.description, "25,000 credits");
    assert.equal(items[0].quantity, 1);

    // Fee line: 6% of 2500 cents = 150 cents. It is revenue, never credits.
    assert.equal(items[1].price_data.unit_amount, 150);
    assert.equal(items[1].price_data.currency, "usd");
    assert.equal(items[1].quantity, 1);

    // The webhook grants off `credit_amount` and reconciles off `fee_cents`.
    const metadata = session.metadata as Record<string, string>;

    assert.equal(metadata.purchase_type, "credits");
    assert.equal(metadata.credit_amount, "25000");
    assert.equal(metadata.fee_cents, "150");
  });

  test("gives both line items a tax code, which Managed Payments requires", async () => {
    const { POST } = await loadCheckoutCreditsRoute();

    await POST(postRequest(CHECKOUT_PATH, { amount: 5 }));
    const session = onlySessionCreate();

    for (const item of lineItems(session)) {
      assert.equal(item.price_data.product_data.tax_code, "txcd_10000000");
    }
    assert.deepEqual(session.managed_payments, { enabled: true });
  });

  test("carries the credit count, not the dollar amount, into the success URL", async () => {
    process.env.NEXT_PUBLIC_SITE_URL = "https://staging.hyperwhisper.test";
    const { POST } = await loadCheckoutCreditsRoute();

    await POST(postRequest(CHECKOUT_PATH, { amount: 7 }));
    const session = onlySessionCreate();

    assert.equal(
      session.success_url,
      "https://staging.hyperwhisper.test/purchase-success?session_id={CHECKOUT_SESSION_ID}&credits=7000",
    );
    assert.equal(session.cancel_url, "https://staging.hyperwhisper.test/credits");
  });

  test("falls back to the production site URL when the env var is unset", async () => {
    const { POST } = await loadCheckoutCreditsRoute();

    await POST(postRequest(CHECKOUT_PATH, { amount: 10 }));
    const session = onlySessionCreate();

    assert.equal(
      session.success_url,
      "https://hyperwhisper.com/purchase-success?session_id={CHECKOUT_SESSION_ID}&credits=10000",
    );
    assert.equal(session.cancel_url, "https://hyperwhisper.com/credits");
  });
});

describe("POST /api/checkout/credits — promotion links", () => {
  const promotion = { id: "promo_stripe", code: "SAVE10", active: true };

  test("uses only the active Stripe promotion id and keeps both line items and credits", async () => {
    behaviour.promotions = [promotion];
    const { POST } = await loadCheckoutCreditsRoute();
    const response = await POST(
      postRequest(CHECKOUT_PATH, {
        amount: 5,
        code: "save10",
        discounts: [{ promotion_code: "promo_untrusted" }],
      }),
    );

    assert.equal(response.status, 200);
    assert.deepEqual(calls.promotionList, [{ code: "save10", active: true, limit: 1 }]);
    const session = onlySessionCreate();
    assert.deepEqual(session.discounts, [{ promotion_code: "promo_stripe" }]);
    assert.ok(!("allow_promotion_codes" in session));
    assert.deepEqual(lineItems(session).map((item) => item.price_data.unit_amount), [500, 30]);
    assert.deepEqual(session.metadata, {
      purchase_type: "credits",
      credit_amount: "5000",
      fee_cents: "30",
    });
  });

  test("an invalid or ineligible link never opens a full-price checkout", async () => {
    const { POST } = await loadCheckoutCreditsRoute();
    for (const promotions of [
      [],
      [{ ...promotion, active: false }],
      [{ ...promotion, code: "OTHER" }],
      [{ ...promotion, customer: "cus_other" }],
    ]) {
      behaviour.promotions = promotions;
      const response = await POST(postRequest(CHECKOUT_PATH, { amount: 5, code: "SAVE10" }));
      assert.equal(response.status, 400);
    }
    assert.deepEqual(calls.sessionCreate, []);
  });

  test("malformed promo codes never reach Stripe", async () => {
    const { POST } = await loadCheckoutCreditsRoute();
    for (const code of [null, 10, ["SAVE10"], { id: "promo_untrusted" }, "  "]) {
      const response = await POST(postRequest(CHECKOUT_PATH, { amount: 5, code }));
      assert.equal(response.status, 400);
    }
    assert.deepEqual(calls.promotionList, []);
    assert.deepEqual(calls.sessionCreate, []);
  });

  test("if Stripe refuses the discount, checkout is never retried at full price", async () => {
    behaviour.promotions = [promotion];
    behaviour.sessionError = new Error("Promotion ineligible");
    const { POST } = await loadCheckoutCreditsRoute();
    const response = await POST(postRequest(CHECKOUT_PATH, { amount: 5, code: "SAVE10" }));

    assert.equal(response.status, 500);
    assert.deepEqual(onlySessionCreate().discounts, [{ promotion_code: "promo_stripe" }]);
  });

  test("no link code keeps manual entry and skips the Stripe lookup", async () => {
    const { POST } = await loadCheckoutCreditsRoute();
    await POST(postRequest(CHECKOUT_PATH, { amount: 5 }));
    assert.deepEqual(calls.promotionList, []);
    assert.equal(onlySessionCreate().allow_promotion_codes, true);
    assert.ok(!("discounts" in onlySessionCreate()));
  });
});

describe("POST /api/checkout/credits — the mint path", () => {
  test("omits license_key from the metadata, so the webhook mints a key", async () => {
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(postRequest(CHECKOUT_PATH, { amount: 5 }));
    const session = onlySessionCreate();
    const metadata = session.metadata as Record<string, string>;

    assert.equal(response.status, 200);
    assert.equal("license_key" in metadata, false);
    assert.equal(session.customer_creation, "always");
    assert.equal("customer" in session, false);
    // A guest has no key to look up, so the database is never asked.
    assert.deepEqual(calls.findAccountByKey, []);
  });

  test("prefills a well-formed guest email, trimmed and lower-cased", async () => {
    const { POST } = await loadCheckoutCreditsRoute();

    await POST(
      postRequest(CHECKOUT_PATH, { amount: 5, email: "  Buyer@Example.COM " }),
    );

    assert.equal(onlySessionCreate().customer_email, "buyer@example.com");
  });

  test("drops an email that is not an address, rather than sending it to Stripe", async () => {
    const { POST } = await loadCheckoutCreditsRoute();

    await POST(postRequest(CHECKOUT_PATH, { amount: 5, email: "not-an-email" }));

    assert.equal("customer_email" in onlySessionCreate(), false);
  });

  test("treats a whitespace-only license key as absent, and still mints", async () => {
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(
      postRequest(CHECKOUT_PATH, {
        amount: 5,
        licenseKey: "   ",
        email: "guest@example.com",
      }),
    );
    const session = onlySessionCreate();
    const metadata = session.metadata as Record<string, string>;

    assert.equal(response.status, 200);
    assert.equal("license_key" in metadata, false);
    // The blank key must not become a lookup that then fails as "Invalid".
    assert.deepEqual(calls.findAccountByKey, []);
    assert.equal(session.customer_creation, "always");
    // A blank key must not suppress the guest email prefill either: the mint
    // path is fully in force, so the key Stripe's webhook mints is emailed.
    assert.equal(session.customer_email, "guest@example.com");
  });
});

describe("POST /api/checkout/credits — a licenseKey that is not a string (#2081)", () => {
  // A present key that is not a string used to fall through to the mint path:
  // the buyer paid and got a second wallet instead of a top-up. Each of these
  // is now a 400 before the database or Stripe is touched.
  const wrongTypedKeys: Array<[string, unknown]> = [
    ["a number", 123],
    ["null", null],
    ["an object", { key: GRANTED_KEY }],
    ["an array", [GRANTED_KEY]],
    ["a boolean", true],
  ];

  for (const [label, licenseKey] of wrongTypedKeys) {
    test(`refuses ${label}, and creates no checkout session`, async () => {
      storeRow(accountKeyRow({ key: GRANTED_KEY, stripeCustomerId: "cus_cached" }));
      const { POST } = await loadCheckoutCreditsRoute();

      const response = await POST(
        postRequest(CHECKOUT_PATH, { amount: 5, licenseKey }),
      );
      const body = await readJson(response);

      assert.equal(response.status, 400);
      assert.deepEqual(body, { error: "licenseKey must be a string" });
      assert.deepEqual(calls.sessionCreate, []);
      assert.deepEqual(calls.findAccountByKey, []);
      assert.deepEqual(calls.customerList, []);
      assert.deepEqual(calls.customerCreate, []);
    });
  }

  test("still tops up the key when it is a string", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY, stripeCustomerId: "cus_cached" }));
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(
      postRequest(CHECKOUT_PATH, { amount: 5, licenseKey: GRANTED_KEY }),
    );
    const metadata = onlySessionCreate().metadata as Record<string, string>;

    assert.equal(response.status, 200);
    // Stripe keeps what it is sent: only the start of the key (#2012).
    assert.equal(metadata.license_key, maskAccountKey(GRANTED_KEY));
    // The webhook finds the row by this, also after a rotation mid-checkout.
    assert.equal(metadata.account_key_id, "key_row_1");
  });

  test("still mints when the key is absent", async () => {
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(postRequest(CHECKOUT_PATH, { amount: 5 }));
    const metadata = onlySessionCreate().metadata as Record<string, string>;

    assert.equal(response.status, 200);
    assert.equal("license_key" in metadata, false);
  });

  test("still mints when the key is an empty string", async () => {
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(
      postRequest(CHECKOUT_PATH, { amount: 5, licenseKey: "" }),
    );
    const metadata = onlySessionCreate().metadata as Record<string, string>;

    assert.equal(response.status, 200);
    assert.equal("license_key" in metadata, false);
    assert.deepEqual(calls.findAccountByKey, []);
  });
});

describe("POST /api/checkout/credits — the top-up path", () => {
  test("refuses a key the database does not hold", async () => {
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(
      postRequest(CHECKOUT_PATH, { amount: 5, licenseKey: "HW-NOPE-0000-0000" }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.error, "Invalid license key");
    assert.deepEqual(calls.sessionCreate, []);
  });

  test("refuses a revoked key, so credits never land on an unusable wallet", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY, status: "revoked" }));
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(
      postRequest(CHECKOUT_PATH, { amount: 5, licenseKey: GRANTED_KEY }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.error, "License is revoked");
    assert.deepEqual(calls.sessionCreate, []);
    assert.deepEqual(calls.customerCreate, []);
  });

  test("refuses a temporary test key, whose bought credits would end with it", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY, expiresAt: new Date(Date.now() + 60_000) }));
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(
      postRequest(CHECKOUT_PATH, { amount: 5, licenseKey: GRANTED_KEY }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.error, "This is a temporary test key; it cannot be topped up.");
    assert.deepEqual(calls.sessionCreate, []);
    assert.deepEqual(calls.customerCreate, []);
  });

  test("refuses a key with no email, which has nowhere to send the receipt", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY, email: "" }));
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(
      postRequest(CHECKOUT_PATH, { amount: 5, licenseKey: GRANTED_KEY }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.error, "License has no email associated");
    assert.deepEqual(calls.sessionCreate, []);
  });

  test("reuses the customer already cached on the license", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY, stripeCustomerId: "cus_cached" }));
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(
      postRequest(CHECKOUT_PATH, { amount: 5, licenseKey: GRANTED_KEY }),
    );
    const session = onlySessionCreate();

    assert.equal(response.status, 200);
    assert.equal(session.customer, "cus_cached");
    assert.equal("customer_creation" in session, false);
    // Nothing to look up and nothing to write back.
    assert.deepEqual(calls.customerList, []);
    assert.deepEqual(calls.customerCreate, []);
    assert.deepEqual(calls.updateAccountKey, []);
  });

  test("finds the customer by email when the license has none cached, and caches it", async () => {
    storeRow(
      accountKeyRow({
        key: GRANTED_KEY,
        email: "topup@example.com",
        stripeCustomerId: null,
      }),
    );
    behaviour.existingCustomers = [{ id: "cus_found" }];
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(
      postRequest(CHECKOUT_PATH, { amount: 5, licenseKey: GRANTED_KEY }),
    );

    assert.equal(response.status, 200);
    assert.deepEqual(calls.customerList, [
      { email: "topup@example.com", limit: 1 },
    ]);
    assert.deepEqual(calls.customerCreate, []);
    assert.deepEqual(calls.updateAccountKey, [
      { id: "key_row_1", updates: { stripeCustomerId: "cus_found" } },
    ]);
    assert.equal(onlySessionCreate().customer, "cus_found");
  });

  test("creates the customer when Stripe knows the email, and caches that", async () => {
    storeRow(
      accountKeyRow({
        key: GRANTED_KEY,
        email: "fresh@example.com",
        stripeCustomerId: null,
      }),
    );
    behaviour.existingCustomers = [];
    behaviour.createdCustomerId = "cus_new";
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(
      postRequest(CHECKOUT_PATH, { amount: 5, licenseKey: GRANTED_KEY }),
    );

    assert.equal(response.status, 200);
    assert.deepEqual(calls.customerCreate, [
      {
        email: "fresh@example.com",
        metadata: { account_key_id: "key_row_1" },
      },
    ]);
    assert.deepEqual(calls.updateAccountKey, [
      { id: "key_row_1", updates: { stripeCustomerId: "cus_new" } },
    ]);
    assert.equal(onlySessionCreate().customer, "cus_new");
  });

  test("trims the key before the lookup", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(
      postRequest(CHECKOUT_PATH, {
        amount: 5,
        licenseKey: `  ${GRANTED_KEY}\n`,
      }),
    );
    const metadata = onlySessionCreate().metadata as Record<string, string>;

    assert.equal(response.status, 200);
    assert.deepEqual(calls.findAccountByKey, [GRANTED_KEY]);
    assert.equal(metadata.license_key, maskAccountKey(GRANTED_KEY));
  });

  test("ignores a supplied email on a top-up, because the license owns the address", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY, stripeCustomerId: "cus_cached" }));
    const { POST } = await loadCheckoutCreditsRoute();

    await POST(
      postRequest(CHECKOUT_PATH, {
        amount: 5,
        licenseKey: GRANTED_KEY,
        email: "someone.else@example.com",
      }),
    );

    assert.equal("customer_email" in onlySessionCreate(), false);
    assert.equal(onlySessionCreate().customer, "cus_cached");
  });
});

describe("POST /api/checkout/credits — a key named by its row id (#2012)", () => {
  const ID = "11111111-1111-4111-8111-111111111111";
  const OWNER = { id: "user_1", email: "Buyer@example.com" };
  const row = () =>
    accountKeyRow({ id: ID, key: GRANTED_KEY, stripeCustomerId: "cus_cached" });
  const buy = async () => {
    const { POST } = await loadCheckoutCreditsRoute();

    // The dashboard's exact body: the null key makes an older server refuse.
    return POST(
      postRequest(CHECKOUT_PATH, { accountKeyId: ID, licenseKey: null, amount: 5 }),
    );
  };

  test("top-up uses the signed-in customer's promotion when codes are shared", async () => {
    storeRow(row());
    behaviour.session = { user: OWNER, session: { signInMethod: "email" } };
    behaviour.promotions = [
      { id: "promo_other", code: "SAVE10", active: true, customer: "cus_other" },
      { id: "promo_owner", code: "SAVE10", active: true, customer: "cus_cached" },
    ];
    const { POST } = await loadCheckoutCreditsRoute();
    const navigated = await buyCreditsAndRedirect({
      accountKeyId: ID,
      amount: 5,
      code: "SAVE10",
      fetchImpl: (path, init) => POST(postRequest(path, init.body)),
      navigate: (url) => assert.equal(url, behaviour.sessionUrl),
      onError: assert.fail,
      reportError: () => assert.fail("unexpected checkout error"),
      checkoutErrorMessage: "Checkout failed",
      genericErrorMessage: "Request failed",
    });

    assert.equal(navigated, true);
    assert.equal(onlySessionCreate().customer, "cus_cached");
    assert.deepEqual(onlySessionCreate().discounts, [{ promotion_code: "promo_owner" }]);
  });

  test("tops up the signed-in owner's key", async () => {
    storeRow(row());
    for (const session of [
      { signInMethod: "email" },
      { signInMethod: "account_key", signInLicenseId: ID },
    ]) {
      calls.sessionCreate.length = 0;
      behaviour.session = { user: OWNER, session };
      assert.equal((await buy()).status, 200);
      const { metadata, customer } = onlySessionCreate();

      assert.deepEqual(metadata, {
        purchase_type: "credits",
        credit_amount: "5000",
        fee_cents: "30",
        license_key: maskAccountKey(GRANTED_KEY),
        account_key_id: ID,
      });
      assert.equal(customer, "cus_cached");
    }
  });

  test("refuses everyone else the same way, and never mints instead", async () => {
    storeRow(row());
    const email = { signInMethod: "email" };

    for (const session of [
      null,
      { user: { id: "user_2", email: OWNER.email }, session: email },
      { user: { id: OWNER.id, email: "moved@example.com" }, session: email },
      { user: OWNER, session: { signInMethod: "account_key", signInLicenseId: "other" } },
      { user: OWNER, session: { signInMethod: null, signInLicenseId: ID } },
    ]) {
      behaviour.session = session;
      const response = await buy();

      assert.equal(response.status, 400, JSON.stringify(session));
      assert.deepEqual(await readJson(response), { error: "Invalid license key" });
    }
    behaviour.session = { user: OWNER, session: email };
    const { POST } = await loadCheckoutCreditsRoute();

    for (const accountKeyId of [null, 7, "", "HW-LIVE", crypto.randomUUID()]) {
      const response = await POST(
        postRequest(CHECKOUT_PATH, { accountKeyId, amount: 5 }),
      );

      assert.equal(response.status, 400, String(accountKeyId));
    }
    assert.deepEqual(calls.sessionCreate, []);
  });

  test("tops up a key stored under the owner's address with capitals (#2917)", async () => {
    storeRow({ ...row(), email: OWNER.email.toUpperCase() });
    behaviour.session = { user: OWNER, session: { signInMethod: "email" } };

    assert.equal((await buy()).status, 200);
    const metadata = onlySessionCreate().metadata as { account_key_id: string };
    assert.equal(metadata.account_key_id, ID);
  });

  test("a revoked key is refused by id too", async () => {
    storeRow({ ...row(), status: "revoked" });
    behaviour.session = { user: OWNER, session: { signInMethod: "email" } };
    const response = await buy();

    assert.equal(response.status, 400);
    assert.deepEqual(calls.sessionCreate, []);
  });
});

describe("POST /api/checkout/credits — Stripe faults", () => {
  // The 500 body is the fixed error alone: the throw's own message goes to the
  // server log only (#2311). A Stripe developer message names the customer id
  // and the key mode, and it used to ride along in `details`.
  const FIXED_500 = { error: "Failed to create checkout session" };

  test("answers a fixed 500 when Stripe returns no checkout URL", async () => {
    behaviour.sessionUrl = null;
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(postRequest(CHECKOUT_PATH, { amount: 5 }));

    assert.equal(response.status, 500);
    assert.deepEqual(await readJson(response), FIXED_500);
  });

  test("a Stripe error naming the customer stays out of the body, and in the log", async () => {
    logLines.length = 0;
    storeRow(accountKeyRow({ key: GRANTED_KEY, stripeCustomerId: "cus_Q8leakedCustomer" }));
    // Built by hand, not from the SDK: only lib/clients/stripe.ts and the
    // webhook files may load `stripe` at runtime (stripe-client-boundary).
    behaviour.sessionError = Object.assign(
      new Error(
        "No such customer: 'cus_Q8leakedCustomer'; a similar object exists in live mode, but a test mode key was used to make this request.",
      ),
      { type: "StripeInvalidRequestError", rawType: "invalid_request_error", statusCode: 400 },
    );
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(
      postRequest(CHECKOUT_PATH, { amount: 5, licenseKey: GRANTED_KEY }),
    );
    const text = await response.text();

    assert.equal(response.status, 500);
    assert.equal(onlySessionCreate().customer, "cus_Q8leakedCustomer");
    assert.doesNotMatch(text, /cus_|No such customer|live mode|test mode/, text);
    assert.deepEqual(JSON.parse(text), FIXED_500);
    assert.ok(
      logLines.some((line) => line.includes("No such customer")),
      logLines.join("\n"),
    );
  });

  test("a non-Error throw answers the same fixed 500, rather than crashing the route", async () => {
    behaviour.sessionError = "stripe exploded";
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(postRequest(CHECKOUT_PATH, { amount: 5 }));

    assert.equal(response.status, 500);
    assert.deepEqual(await readJson(response), FIXED_500);
  });
});

describe("POST /api/checkout/credits — a DrizzleQueryError stays out of the log and the body (#1049)", () => {
  test("a failed top-up lookup answers 500 with no SQL, address or key", async () => {
    logLines.length = 0;
    behaviour.lookupError = leakyDbError();
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(
      postRequest(CHECKOUT_PATH, { amount: 5, licenseKey: GRANTED_KEY }),
    );
    const text = await response.text();

    assert.equal(response.status, 500);
    assert.deepEqual(leakyLines([text]), [], text);
    assert.deepEqual(JSON.parse(text), {
      error: "Failed to create checkout session",
    });
    assert.deepEqual(leakyLines(logLines), []);
    assert.ok(logLines.some((line) => line.includes(SESSION_INDEX)), logLines.join("\n"));
    assert.deepEqual(calls.sessionCreate, []);
  });
});

describe("GET /api/license/credits", () => {
  test("requires a license_key query parameter", async () => {
    const { GET } = await loadLicenseCreditsRoute();

    const response = await GET(getRequest(CREDITS_PATH));
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.error, "license_key is required");
    assert.deepEqual(calls.findAccountByKey, []);
  });

  test("treats an empty license_key as missing", async () => {
    const { GET } = await loadLicenseCreditsRoute();

    const response = await GET(getRequest(`${CREDITS_PATH}?license_key=`));
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.error, "license_key is required");
    assert.deepEqual(calls.findAccountByKey, []);
  });

  test("treats a whitespace-only license_key as missing, without a lookup (#2319)", async () => {
    const { GET } = await loadLicenseCreditsRoute();

    const response = await GET(getRequest(`${CREDITS_PATH}?license_key=%20%20%20`));
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.error, "license_key is required");
    assert.deepEqual(calls.findAccountByKey, []);
  });

  test("reports the balance and the Stripe customer for a granted key", async () => {
    storeRow(
      accountKeyRow({
        key: GRANTED_KEY,
        userId: "user_42",
        stripeCustomerId: "cus_42",
      }),
    );
    behaviour.creditBalance = 1_337;
    const { GET } = await loadLicenseCreditsRoute();

    const response = await GET(
      getRequest(`${CREDITS_PATH}?license_key=${GRANTED_KEY}`),
    );
    const body = await readJson(response);

    assert.equal(response.status, 200);
    assert.equal(body.credits, 1_337);
    assert.equal(body.stripe_customer_id, "cus_42");
    // The balance belongs to the user, not to the key.
    assert.deepEqual(calls.getCreditBalance, ["user_42"]);
  });

  test("takes the key from the Authorization header, which wins over the query (#2012)", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY, userId: "user_42" }));
    behaviour.creditBalance = 7;
    const { GET } = await loadLicenseCreditsRoute();

    for (const query of ["", `?license_key=${SECOND_KEY}`]) {
      logLines.length = 0;
      calls.findAccountByKey.length = 0;
      const response = await GET(
        getRequest(`${CREDITS_PATH}${query}`, {
          authorization: `bearer ${GRANTED_KEY}`,
        }),
      );

      assert.equal(response.status, 200);
      assert.equal((await readJson(response)).credits, 7);
      assert.deepEqual(calls.findAccountByKey, [GRANTED_KEY]);
      const logged = logLines.join("\n");

      assert.match(logged, /"accountKeySource":"header"/);
      assert.ok(!logged.includes(GRANTED_KEY), logged);
    }
  });

  test("an Authorization header that is not a bearer key leaves the query in charge (#2012)", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    const { GET } = await loadLicenseCreditsRoute();

    for (const authorization of ["Basic dXNlcjpwYXNz", "Bearer ", GRANTED_KEY]) {
      logLines.length = 0;
      const response = await GET(
        getRequest(`${CREDITS_PATH}?license_key=${GRANTED_KEY}`, { authorization }),
      );

      assert.equal(response.status, 200);
      const logged = logLines.join("\n");

      assert.match(logged, /"accountKeySource":"query"/);
      assert.ok(!logged.includes(GRANTED_KEY), logged);
    }
  });

  test("reports one opaque credit_pool_id for every key a user owns (#2026)", async () => {
    process.env.CREDIT_POOL_ID_SECRET = POOL_SECRET;
    storeRow(accountKeyRow({ id: "key_a", key: GRANTED_KEY, userId: "user_42" }));
    storeRow(accountKeyRow({ id: "key_b", key: SECOND_KEY, userId: "user_42" }));
    storeRow(accountKeyRow({ id: "key_c", key: OTHER_USER_KEY, userId: "user_43" }));
    const { GET } = await loadLicenseCreditsRoute();

    const poolOf = async (key: string) =>
      (await readJson(await GET(getRequest(`${CREDITS_PATH}?license_key=${key}`))))
        .credit_pool_id;
    const first = await poolOf(GRANTED_KEY);
    const second = await poolOf(SECOND_KEY);
    const other = await poolOf(OTHER_USER_KEY);

    assert.match(String(first), /^[0-9a-f]{64}$/);
    assert.equal(second, first);
    assert.notEqual(other, first);
    assert.ok(!String(first).includes("user_42"));
  });

  test("leaves credit_pool_id out when its secret is not set (#2026)", async () => {
    delete process.env.CREDIT_POOL_ID_SECRET;
    storeRow(accountKeyRow({ key: GRANTED_KEY, userId: "user_42" }));
    const { GET } = await loadLicenseCreditsRoute();

    const response = await GET(
      getRequest(`${CREDITS_PATH}?license_key=${GRANTED_KEY}`),
    );
    const body = await readJson(response);

    assert.equal(response.status, 200);
    assert.ok(!("credit_pool_id" in body));
  });

  test("refuses a key the database does not hold", async () => {
    const { GET } = await loadLicenseCreditsRoute();

    const response = await GET(
      getRequest(`${CREDITS_PATH}?license_key=HW-NOPE-0000-0000`),
    );
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.error, "License key not found");
    assert.deepEqual(calls.getCreditBalance, []);
  });

  test("refuses a revoked key without reading its balance", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY, status: "revoked" }));
    const { GET } = await loadLicenseCreditsRoute();

    const response = await GET(
      getRequest(`${CREDITS_PATH}?license_key=${GRANTED_KEY}`),
    );
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.error, "License is revoked");
    assert.deepEqual(calls.getCreditBalance, []);
  });

  test("trims the key before the lookup", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    const { GET } = await loadLicenseCreditsRoute();

    const response = await GET(
      getRequest(`${CREDITS_PATH}?license_key=${encodeURIComponent(`  ${GRANTED_KEY}  `)}`),
    );

    assert.equal(response.status, 200);
    assert.deepEqual(calls.findAccountByKey, [GRANTED_KEY]);
  });

  test("answers 500 when the balance read fails", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    behaviour.balanceError = new Error("connection terminated");
    const { GET } = await loadLicenseCreditsRoute();

    const response = await GET(
      getRequest(`${CREDITS_PATH}?license_key=${GRANTED_KEY}`),
    );
    const body = await readJson(response);

    assert.equal(response.status, 500);
    assert.equal(body.error, "Failed to get credit balance");
  });
});

describe("POST /api/license/credits", () => {
  test("requires a license_key", async () => {
    const { POST } = await loadLicenseCreditsRoute();

    const response = await POST(chargeRequest(CREDITS_PATH, { amount: 10 }));
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.error, "license_key is required");
    assert.deepEqual(calls.deductCreditBalance, []);
  });

  test("refuses a non-string license_key", async () => {
    const { POST } = await loadLicenseCreditsRoute();

    const response = await POST(
      chargeRequest(CREDITS_PATH, { license_key: 12345, amount: 10 }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.error, "license_key is required");
    assert.deepEqual(calls.findAccountByKey, []);
  });

  test("treats a whitespace-only license_key as missing, without a lookup (#2319)", async () => {
    const { POST } = await loadLicenseCreditsRoute();

    const response = await POST(
      chargeRequest(CREDITS_PATH, { license_key: "   ", amount: 1 }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.error, "license_key is required");
    assert.deepEqual(calls.findAccountByKey, []);
    assert.deepEqual(calls.deductCreditBalance, []);
  });

  test("refuses a zero or negative amount before any lookup", async () => {
    const { POST } = await loadLicenseCreditsRoute();

    for (const amount of [0, -5]) {
      resetHarness();
      const response = await POST(
        chargeRequest(CREDITS_PATH, { license_key: GRANTED_KEY, amount }),
      );
      const body = await readJson(response);

      assert.equal(response.status, 400);
      assert.equal(body.error, "amount must be a finite positive number");
      assert.deepEqual(calls.findAccountByKey, []);
    }
  });

  test("refuses an amount finer than the 2-decimal column scale", async () => {
    const { POST } = await loadLicenseCreditsRoute();

    const response = await POST(
      chargeRequest(CREDITS_PATH, { license_key: GRANTED_KEY, amount: 0.005 }),
    );
    const body = await readJson(response);

    // Postgres would round 0.005 away and deduct nothing.
    assert.equal(response.status, 400);
    assert.equal(body.error, "amount must have at most 2 decimal places");
    assert.deepEqual(calls.deductCreditBalance, []);
  });

  test("refuses an amount above the per-call ceiling", async () => {
    const { POST } = await loadLicenseCreditsRoute();

    const response = await POST(
      chargeRequest(CREDITS_PATH, { license_key: GRANTED_KEY, amount: 1_000_001 }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.error, "amount must be 1000000 or less");
    assert.deepEqual(calls.deductCreditBalance, []);
  });

  test("deducts from the user behind the key and reports the new balance", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY, userId: "user_42" }));
    behaviour.balanceAfterDeduct = 890.5;
    const { POST } = await loadLicenseCreditsRoute();

    const response = await POST(
      chargeRequest(CREDITS_PATH, { license_key: GRANTED_KEY, amount: 109.5 }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 200);
    assert.equal(body.credits_remaining, 890.5);
    assert.equal(body.credits_deducted, 109.5);
    assert.deepEqual(calls.deductCreditBalance, [
      { userId: "user_42", amount: 109.5 },
    ]);
  });

  test("names the same credit_pool_id as GET on the deduction reply (#2026)", async () => {
    process.env.CREDIT_POOL_ID_SECRET = POOL_SECRET;
    storeRow(accountKeyRow({ id: "key_a", key: GRANTED_KEY, userId: "user_42" }));
    storeRow(accountKeyRow({ id: "key_b", key: SECOND_KEY, userId: "user_42" }));
    const { GET, POST } = await loadLicenseCreditsRoute();

    const charged = await readJson(
      await POST(chargeRequest(CREDITS_PATH, { license_key: GRANTED_KEY, amount: 1 })),
    );
    const sibling = await readJson(
      await POST(chargeRequest(CREDITS_PATH, { license_key: SECOND_KEY, amount: 1 })),
    );
    const balance = await readJson(
      await GET(getRequest(`${CREDITS_PATH}?license_key=${GRANTED_KEY}`)),
    );

    assert.match(String(charged.credit_pool_id), /^[0-9a-f]{64}$/);
    assert.equal(sibling.credit_pool_id, charged.credit_pool_id);
    assert.equal(balance.credit_pool_id, charged.credit_pool_id);
  });

  test("leaves credit_pool_id off the deduction reply when its secret is not set (#2026)", async () => {
    delete process.env.CREDIT_POOL_ID_SECRET;
    storeRow(accountKeyRow({ key: GRANTED_KEY, userId: "user_42" }));
    const { POST } = await loadLicenseCreditsRoute();

    const response = await POST(
      chargeRequest(CREDITS_PATH, { license_key: GRANTED_KEY, amount: 1 }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 200);
    assert.ok(!("credit_pool_id" in body));
  });

  test("refuses a key the database does not hold", async () => {
    const { POST } = await loadLicenseCreditsRoute();

    const response = await POST(
      chargeRequest(CREDITS_PATH, {
        license_key: "HW-NOPE-0000-0000",
        amount: 10,
      }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.error, "License key not found");
    assert.deepEqual(calls.deductCreditBalance, []);
  });

  test("refuses a revoked key, so a revoked wallet cannot keep spending", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY, status: "revoked" }));
    const { POST } = await loadLicenseCreditsRoute();

    const response = await POST(
      chargeRequest(CREDITS_PATH, { license_key: GRANTED_KEY, amount: 10 }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.error, "License is revoked");
    assert.deepEqual(calls.deductCreditBalance, []);
  });

  test("trims the key before the lookup", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    const { POST } = await loadLicenseCreditsRoute();

    const response = await POST(
      chargeRequest(CREDITS_PATH, {
        license_key: `  ${GRANTED_KEY}  `,
        amount: 10,
      }),
    );

    assert.equal(response.status, 200);
    assert.deepEqual(calls.findAccountByKey, [GRANTED_KEY]);
  });

  test("answers 409 when the decrement itself fails, so the caller retries", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    behaviour.deductError = new Error("deadlock detected");
    const { POST } = await loadLicenseCreditsRoute();

    const response = await POST(
      chargeRequest(CREDITS_PATH, { license_key: GRANTED_KEY, amount: 10 }),
    );
    const body = await readJson(response);

    // 409 and not 500: a retry is the right move, and the caller distinguishes
    // the two.
    assert.equal(response.status, 409);
    assert.equal(body.error, "Failed to deduct credits. Please retry.");
  });

  test("answers 400 when the body is not JSON at all", async () => {
    const { POST } = await loadLicenseCreditsRoute();

    const response = await POST(chargeRequest(CREDITS_PATH, "not json"));
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.deepEqual(body, { error: "Invalid request body", code: "invalid_json", docs: "https://hyperwhisper.com/docs/cloud-errors#invalid_json" });
    assert.deepEqual(calls.deductCreditBalance, []);
  });

  test("answers 500 when the lookup itself throws", async () => {
    behaviour.lookupError = new Error("connection terminated");
    const { POST } = await loadLicenseCreditsRoute();

    const response = await POST(
      chargeRequest(CREDITS_PATH, { license_key: GRANTED_KEY, amount: 10 }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 500);
    assert.equal(body.error, "Failed to deduct credits");
    assert.deepEqual(calls.deductCreditBalance, []);
  });
});

describe("only HyperWhisper Cloud can charge credits (#2021)", () => {
  interface Case {
    name: string;
    headers: Record<string, string>;
    result: string;
    caller: string;
    /** Our own faults are errors; what a caller sent is not. */
    level: "log" | "error";
    secret?: string | null;
    readError?: Error;
  }

  const WRONG = "x".repeat(INTERNAL_SECRET.length);
  const cases: Case[] = [
    { name: "right", headers: { "x-internal-secret": INTERNAL_SECRET, "user-agent": "Bun/1.3.0" }, result: "right", caller: "service", level: "log" },
    { name: "wrong, same length", headers: { "x-internal-secret": WRONG }, result: "wrong", caller: "none", level: "log" },
    { name: "wrong, other length", headers: { "x-internal-secret": "nope", "user-agent": "curl/8.0" }, result: "wrong", caller: "other", level: "log" },
    { name: "missing", headers: { "user-agent": "HyperWhisper/2.53" }, result: "missing", caller: "app", level: "log" },
    { name: "empty", headers: { "x-internal-secret": "" }, result: "missing", caller: "none", level: "log" },
    { name: "not configured", headers: { "x-internal-secret": INTERNAL_SECRET }, result: "not_configured", caller: "none", level: "error", secret: null },
    {
      name: "a check that throws",
      headers: { "x-internal-secret": INTERNAL_SECRET },
      result: "check_failed",
      caller: "none",
      level: "error",
      readError: new Error(`cannot compare ${INTERNAL_SECRET}`),
    },
  ];

  const [right, ...refused] = cases;
  const REFUSAL = {
    error: "Only HyperWhisper Cloud can charge credits",
    code: "cloud_only",
    docs: "https://hyperwhisper.com/docs/cloud-errors#cloud_only",
  };
  const ADDRESSES = [
    [CREDITS_PATH, loadLicenseCreditsRoute],
    ["/api/account/credits", loadAccountCreditsRoute],
  ] as const;

  const callerLines = () => logLines.filter((line) => line.includes("credits.caller_check"));

  const callerLine = ({ level, result, caller }: Case, path: string) =>
    `${level} ${JSON.stringify({ event: "credits.caller_check", result, caller, path })}`;

  const setUp = ({ secret, readError }: Case) => {
    resetHarness();
    logLines.length = 0;
    if (secret === null) fakeEnv.secret = undefined;
    fakeEnv.readError = readError ?? null;
    storeRow(accountKeyRow({ key: GRANTED_KEY, userId: "user_42" }));
    behaviour.balanceAfterDeduct = 90;
  };

  const assertNothingSecretLogged = ({ headers }: Case) => {
    const logged = logLines.join("\n");

    for (const hidden of [INTERNAL_SECRET, headers["x-internal-secret"], GRANTED_KEY]) {
      if (hidden) assert.ok(!logged.includes(hidden), logged);
    }
  };

  const BODIES = [
    ["a good body", { license_key: GRANTED_KEY, amount: 10 }],
    ["a malformed body", "{not json"],
    ["a huge body", { license_key: GRANTED_KEY, amount: 10, pad: "x".repeat(64 * 1024) }],
  ] as const;

  for (const [path, load] of ADDRESSES) {
    test(`${path}, right: today's answer, one deduction, one line`, async () => {
      setUp(right);
      const { POST } = await load();

      const response = await POST(
        postRequest(path, { license_key: GRANTED_KEY, amount: 10 }, right.headers),
      );

      assert.equal(response.status, 200);
      assert.deepEqual(await readJson(response), { credits_remaining: 90, credits_deducted: 10 });
      assert.deepEqual(calls.findAccountByKey, [GRANTED_KEY]);
      assert.deepEqual(calls.deductCreditBalance, [{ userId: "user_42", amount: 10 }]);
      assert.deepEqual(callerLines(), [callerLine(right, path)]);
      assertNothingSecretLogged(right);
    });

    for (const entry of refused) {
      for (const [label, body] of BODIES) {
        test(`${path}, ${entry.name}, ${label}: 401, unread, no lookup, no deduction, one line`, async () => {
          setUp(entry);
          const { POST } = await load();
          const request = postRequest(path, body, entry.headers);

          const response = await POST(request);

          assert.equal(response.status, 401);
          assert.deepEqual(await readJson(response), REFUSAL);
          assert.equal(request.bodyUsed, false);
          assert.deepEqual(calls.findAccountByKey, []);
          assert.deepEqual(calls.deductCreditBalance, []);
          // The caller line is the only line.
          assert.deepEqual(logLines, [callerLine(entry, path)]);
          assertNothingSecretLogged(entry);
        });
      }
    }

    for (const [label, headers] of [
      ["without the header", {}],
      ["with a wrong one", { "x-internal-secret": WRONG }],
    ] as const) {
      test(`GET ${path} ${label}: still 200, no caller line`, async () => {
        setUp(right);
        const { GET } = await load();

        const response = await GET(
          getRequest(path, { authorization: `Bearer ${GRANTED_KEY}`, ...headers }),
        );

        assert.equal(response.status, 200);
        assert.equal((await readJson(response)).credits, 4_200);
        assert.deepEqual(callerLines(), []);
      });
    }
  }
});

describe("/api/license/credits — a DrizzleQueryError stays out of the log and the body (#1049)", () => {
  /** Nothing leaks, and the redacted diagnosis (the constraint) is still logged. */
  function assertRedacted(text: string): void {
    assert.deepEqual(leakyLines([text]), [], text);
    assert.deepEqual(leakyLines(logLines), [], logLines.join("\n"));
    assert.ok(logLines.some((line) => line.includes(SESSION_INDEX)), logLines.join("\n"));
  }

  test("GET: a failed balance lookup answers 500 and logs it redacted", async () => {
    logLines.length = 0;
    behaviour.lookupError = leakyDbError();
    const { GET } = await loadLicenseCreditsRoute();

    const response = await GET(getRequest(`${CREDITS_PATH}?license_key=${GRANTED_KEY}`));
    const text = await response.text();

    assert.equal(response.status, 500);
    assert.deepEqual(JSON.parse(text), { error: "Failed to get credit balance", code: "balance_check_failed", docs: "https://hyperwhisper.com/docs/cloud-errors#balance_check_failed" });
    assertRedacted(text);
  });

  test("POST: a failed decrement answers 409 and logs it redacted", async () => {
    logLines.length = 0;
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    behaviour.deductError = leakyDbError();
    const { POST } = await loadLicenseCreditsRoute();

    const response = await POST(
      chargeRequest(CREDITS_PATH, { license_key: GRANTED_KEY, amount: 10 }),
    );
    const text = await response.text();

    assert.equal(response.status, 409);
    assert.deepEqual(JSON.parse(text), { error: "Failed to deduct credits. Please retry.", code: "charge_failed", docs: "https://hyperwhisper.com/docs/cloud-errors#charge_failed" });
    assertRedacted(text);
  });

  test("POST: a failed lookup answers 500 and logs it redacted", async () => {
    logLines.length = 0;
    behaviour.lookupError = leakyDbError();
    const { POST } = await loadLicenseCreditsRoute();

    const response = await POST(
      chargeRequest(CREDITS_PATH, { license_key: GRANTED_KEY, amount: 10 }),
    );
    const text = await response.text();

    assert.equal(response.status, 500);
    assert.deepEqual(JSON.parse(text), { error: "Failed to deduct credits", code: "charge_failed", docs: "https://hyperwhisper.com/docs/cloud-errors#charge_failed" });
    assert.deepEqual(calls.deductCreditBalance, []);
    assertRedacted(text);
  });
});

describe("/api/account/credits is the same handler as /api/license/credits", () => {
  test("re-exports both license handlers themselves", async () => {
    // New app releases call /api/account/credits; installed builds and
    // HyperWhisper Cloud call /api/license/credits. Identity is the only check
    // that stays true when the license handler changes.
    const account = await loadAccountCreditsRoute();
    const license = await loadLicenseCreditsRoute();

    assert.equal(account.GET, license.GET);
    assert.equal(account.POST, license.POST);
  });

  test("the account path refuses a revoked key without deducting", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY, status: "revoked" }));
    const { POST } = await loadAccountCreditsRoute();

    const response = await POST(
      chargeRequest("/api/account/credits", { license_key: GRANTED_KEY, amount: 10 }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.error, "License is revoked");
    assert.deepEqual(calls.deductCreditBalance, []);
  });
});

describe("an unparseable credits request is logged without its contents (#1207)", () => {
  /**
   * A made-up key, sent unquoted so the JSON does not parse. V8's SyntaxError
   * message quotes the input around the fault, so part of this key is IN the
   * parser's message: logging the error, or returning its message, leaks it.
   */
  const SECRET = "HW-7Q2Z-K9X4";
  const MALFORMED = `{"license_key":${SECRET}}`;

  /** Every 4-character piece of the secret, so a partial quote is caught too. */
  const fragments = Array.from({ length: SECRET.length - 3 }, (_, i) =>
    SECRET.slice(i, i + 4),
  );

  function assertNoFragment(text: string): void {
    for (const piece of fragments) {
      assert.ok(!text.includes(piece), `leaked "${piece}": ${text}`);
    }
  }

  beforeEach(() => {
    logLines.length = 0;
  });

  test("the fixture is a real leak risk: the parser's message quotes the key", () => {
    // Guards against a vacuous test: if V8 stopped quoting the input, the
    // fragment checks below would pass whatever the route logged.
    assert.throws(
      () => JSON.parse(MALFORMED),
      (err: unknown) =>
        err instanceof SyntaxError &&
        fragments.some((piece) => err.message.includes(piece)),
    );
  });

  for (const [label, path, load] of [
    ["Credits deduction", CREDITS_PATH, loadLicenseCreditsRoute],
    ["Credits deduction", "/api/account/credits", loadAccountCreditsRoute],
    ["Credit checkout", CHECKOUT_PATH, loadCheckoutCreditsRoute],
  ] as const) {
    test(`${path}: 400, one redacted log line, no key in the reply`, async () => {
      const { POST } = await load();

      const response = await POST(
        (path === CHECKOUT_PATH ? postRequest : chargeRequest)(path, MALFORMED, {
          "content-length": String(Buffer.byteLength(MALFORMED, "utf8")),
        }),
      );
      const text = await response.text();

      assert.equal(response.status, 400);
      assert.deepEqual(JSON.parse(text), {
        error: "Invalid request body",
        // The checkout route carries no code.
        ...(path === CHECKOUT_PATH ? {} : { code: "invalid_json", docs: "https://hyperwhisper.com/docs/cloud-errors#invalid_json" }),
      });
      assertNoFragment(text);
      assert.deepEqual(calls.findAccountByKey, []);
      assert.deepEqual(calls.deductCreditBalance, []);
      assert.deepEqual(calls.sessionCreate, []);

      // The deduction also writes its one caller line (#2021), checked for the key too.
      assertNoFragment(logLines.join("\n"));
      const lines = logLines.filter((entry) => !entry.includes("credits.caller_check"));

      assert.equal(lines.length, 1, logLines.join("\n"));
      const [line] = lines;

      assert.ok(line.includes(`${label}: request JSON did not parse`), line);
      assert.ok(line.includes("SyntaxError"), line);
      assert.ok(line.includes("application/json"), line);
      assert.ok(line.includes(`contentLength: '${MALFORMED.length}'`), line);
      assertNoFragment(line);
    });
  }
});

describe("a licence key containing a NUL byte is a 400, not a 500 (#2079)", () => {
  /** What Postgres does with 0x00 in a text parameter (SQLSTATE 22021). */
  function postgresRefusesNul(): Error {
    return Object.assign(
      new Error('invalid byte sequence for encoding "UTF8": 0x00'),
      { code: "22021" },
    );
  }

  test("GET /api/license/credits", async () => {
    behaviour.lookupError = postgresRefusesNul();
    const { GET } = await loadLicenseCreditsRoute();

    const response = await GET(getRequest(`${CREDITS_PATH}?license_key=hw-%00abc`));

    assert.equal(response.status, 400);
    assert.deepEqual(await readJson(response), { error: "License key not found", code: "license_key_not_found", docs: "https://hyperwhisper.com/docs/cloud-errors#license_key_not_found" });
    assert.deepEqual(calls.findAccountByKey, []);
  });

  test("POST /api/license/credits deducts nothing", async () => {
    behaviour.lookupError = postgresRefusesNul();
    const { POST } = await loadLicenseCreditsRoute();

    const response = await POST(
      chargeRequest(CREDITS_PATH, { license_key: "hw-\0abc", amount: 1 }),
    );

    assert.equal(response.status, 400);
    assert.deepEqual(await readJson(response), { error: "License key not found", code: "license_key_not_found", docs: "https://hyperwhisper.com/docs/cloud-errors#license_key_not_found" });
    assert.deepEqual(calls.findAccountByKey, []);
    assert.deepEqual(calls.deductCreditBalance, []);
  });

  test("POST /api/checkout/credits opens no checkout session", async () => {
    behaviour.lookupError = postgresRefusesNul();
    const { POST } = await loadCheckoutCreditsRoute();

    const response = await POST(
      postRequest(CHECKOUT_PATH, { amount: 5, licenseKey: "HW-AAAA\0" }),
    );

    assert.equal(response.status, 400);
    assert.deepEqual(await readJson(response), { error: "Invalid license key" });
    assert.deepEqual(calls.findAccountByKey, []);
    assert.deepEqual(calls.sessionCreate, []);
  });
});
