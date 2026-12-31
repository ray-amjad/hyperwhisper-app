/**
 * The three public license endpoints, driven as HTTP.
 *
 * These routes are the server-side entitlement gate: every installed macOS,
 * Windows and iOS build asks them whether a key may be used, and HyperWhisper
 * Cloud asks `/validate` for the credit balance it bills against. A wrong
 * answer here either gives the product away or locks a paying customer out, so
 * the tests below assert the reply a client actually reads — status, `valid`,
 * `reason`, and which fields are present — not that a mock was called.
 *
 * Collaborators are replaced at the module boundary in
 * `license-routes-harness.ts`; the route modules themselves are the real ones.
 */
import assert from "node:assert/strict";
import { after, afterEach, before, beforeEach, describe, test } from "node:test";

import {
  accountKeyRow,
  behaviour,
  calls,
  fakeEnv,
  INTERNAL_SECRET,
  loadAccountActivateRoute,
  loadAccountDeactivateRoute,
  loadAccountValidateRoute,
  loadActivateRoute,
  loadDeactivateRoute,
  loadValidateRoute,
  logLines,
  postRequest,
  resetHarness,
  restoreRouteLogging,
  silenceRouteLogging,
  storeRow,
  warnLines,
} from "./license-routes-harness";
import { leakyDbError, leakyLines, SESSION_INDEX } from "./db-error-fixture";

const VALIDATE_PATH = "/api/license/validate";
const ACTIVATE_PATH = "/api/license/activate";
const DEACTIVATE_PATH = "/api/license/deactivate";

/** A made-up key string. Only the fake database in the harness knows it. */
const GRANTED_KEY = "HW-TEST-0000-0001";

type JsonBody = Record<string, unknown>;

async function readJson(response: Response): Promise<JsonBody> {
  return (await response.json()) as JsonBody;
}

before(() => {
  silenceRouteLogging();
});

after(() => {
  restoreRouteLogging();
});

beforeEach(() => {
  resetHarness();
});

describe("POST /api/license/validate", () => {
  test("rejects a rate-limited caller before it touches the database", async () => {
    behaviour.rateLimitSuccess = false;
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    const { POST } = await loadValidateRoute();

    const response = await POST(
      postRequest(VALIDATE_PATH, { license_key: GRANTED_KEY }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 429);
    assert.match(response.headers.get("retry-after") ?? "", /^[1-9]\d*$/);
    assert.equal(body.code, "rate_limited");
    assert.equal(body.valid, false);
    // A throttled request is not an entitlement verdict: the client must keep
    // reporting it. See `LicenseInvalidReason`.
    assert.equal(body.reason, "lookup_failed");
    assert.deepEqual(calls.findAccountByKey, []);
  });

  test("keys the rate limiter on cf-connecting-ip, not the forgeable forwarded chain", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    const { POST } = await loadValidateRoute();

    await POST(
      postRequest(
        VALIDATE_PATH,
        { license_key: GRANTED_KEY },
        {
          "cf-connecting-ip": "203.0.113.7",
          "x-forwarded-for": "198.51.100.9, 203.0.113.7",
          "x-vercel-forwarded-for": "198.51.100.9",
        },
      ),
    );

    assert.deepEqual(calls.rateLimit, ["203.0.113.7"]);
  });

  test("a call with the internal secret counts on the cloud's own allowance", async () => {
    // The public allowance for this address is spent.
    behaviour.rateLimitSuccess = false;
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    const { POST } = await loadValidateRoute();

    const response = await POST(
      postRequest(
        VALIDATE_PATH,
        { license_key: GRANTED_KEY },
        {
          "cf-connecting-ip": "203.0.113.7",
          "x-internal-secret": INTERNAL_SECRET,
        },
      ),
    );

    assert.equal(response.status, 200);
    assert.deepEqual(calls.cloudRateLimit, ["203.0.113.7"]);
    assert.deepEqual(calls.rateLimit, []);
  });

  for (const [name, configured, sent] of [
    ["a wrong secret", INTERNAL_SECRET, "not-the-secret"],
    ["no secret sent", INTERNAL_SECRET, undefined],
    ["the secret unset here", undefined, INTERNAL_SECRET],
    ["an empty secret on both sides", "", ""],
  ] as const) {
    test(`${name}: answered as a public call, on the public allowance`, async () => {
      fakeEnv.HYPERWHISPER_INTERNAL_SECRET = configured;
      storeRow(accountKeyRow({ key: GRANTED_KEY }));
      const { POST } = await loadValidateRoute();
      const send = () =>
        POST(
          postRequest(
            VALIDATE_PATH,
            { license_key: GRANTED_KEY },
            {
              "cf-connecting-ip": "203.0.113.7",
              ...(sent === undefined ? {} : { "x-internal-secret": sent }),
            },
          ),
        );

      assert.equal((await send()).status, 200);
      behaviour.rateLimitSuccess = false;
      assert.equal((await send()).status, 429);
      assert.deepEqual(calls.cloudRateLimit, []);
    });
  }

  test("falls back to a single bucket when no header carries a usable address", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    const { POST } = await loadValidateRoute();

    await POST(
      postRequest(
        VALIDATE_PATH,
        { license_key: GRANTED_KEY },
        { "x-forwarded-for": "not-an-ip" },
      ),
    );

    assert.deepEqual(calls.rateLimit, ["unknown"]);
  });

  test("rejects a body that is not JSON", async () => {
    const { POST } = await loadValidateRoute();

    const response = await POST(postRequest(VALIDATE_PATH, "{not json"));
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.valid, false);
    assert.equal(body.reason, "bad_request");
    assert.deepEqual(calls.findAccountByKey, []);
  });

  test("rejects a body whose license_key is absent or not a string", async () => {
    const { POST } = await loadValidateRoute();

    for (const body of [{}, { license_key: 12345 }, { license_key: null }, []]) {
      const response = await POST(postRequest(VALIDATE_PATH, body));
      const json = await readJson(response);

      assert.equal(response.status, 400, `body ${JSON.stringify(body)}`);
      assert.equal(json.valid, false);
      assert.equal(json.reason, "bad_request");
    }
    assert.deepEqual(calls.findAccountByKey, []);
  });

  test("rejects an empty license_key rather than looking it up", async () => {
    const { POST } = await loadValidateRoute();

    const response = await POST(postRequest(VALIDATE_PATH, { license_key: "" }));
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.reason, "bad_request");
    assert.deepEqual(calls.findAccountByKey, []);
  });

  test("rejects a whitespace-only license_key as required, not as unknown (#2080)", async () => {
    const { POST } = await loadValidateRoute();

    for (const body of [
      { license_key: "   " },
      { license_key: " \t\n " },
      { license_key: "   ", probe_only: true },
    ]) {
      const response = await POST(postRequest(VALIDATE_PATH, body));
      const json = await readJson(response);

      assert.equal(response.status, 400, `body ${JSON.stringify(body)}`);
      assert.equal(json.valid, false);
      assert.equal(json.error, "License key is required");
      assert.equal(json.reason, "bad_request");
    }
    assert.deepEqual(calls.findAccountByKey, []);
  });

  test("still accepts a granted key sent with surrounding whitespace", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    const { POST } = await loadValidateRoute();

    const response = await POST(
      postRequest(VALIDATE_PATH, { license_key: `  ${GRANTED_KEY}\n` }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 200);
    assert.equal(body.valid, true);
  });

  test("rejects a key the database does not hold", async () => {
    const { POST } = await loadValidateRoute();

    const response = await POST(
      postRequest(VALIDATE_PATH, { license_key: "HW-TEST-NOPE-0000" }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.valid, false);
    assert.equal(body.error, "License key not found");
    // An unknown key is an ordinary verdict, so the client must NOT alert.
    assert.equal(body.reason, "not_entitled");
  });

  test("rejects a key whose status is not granted, and names the status", async () => {
    for (const status of ["revoked", "disabled", "expired"]) {
      resetHarness();
      storeRow(accountKeyRow({ key: GRANTED_KEY, status }));
      const { POST } = await loadValidateRoute();

      const response = await POST(
        postRequest(VALIDATE_PATH, { license_key: GRANTED_KEY }),
      );
      const body = await readJson(response);

      assert.equal(response.status, 400, status);
      assert.equal(body.valid, false, status);
      assert.equal(body.error, `License is ${status}`);
      assert.equal(body.reason, "not_entitled");
      assert.deepEqual(calls.getCreditBalance, []);
    }
  });

  test("trims the key before the lookup, so a pasted key with whitespace still validates", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    const { POST } = await loadValidateRoute();

    const response = await POST(
      postRequest(VALIDATE_PATH, { license_key: `  ${GRANTED_KEY}\n` }),
    );

    assert.equal(response.status, 200);
    assert.deepEqual(await readJson(response), { valid: true });
    assert.deepEqual(calls.findAccountByKey, [GRANTED_KEY]);
  });

  test("answers a granted key with valid:true and nothing else", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    const { POST } = await loadValidateRoute();

    const response = await POST(
      postRequest(VALIDATE_PATH, { license_key: GRANTED_KEY }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 200);
    // The basic reply must not leak the balance or the Stripe customer id to a
    // caller that did not ask for them, and must not pay for the balance read.
    assert.deepEqual(body, { valid: true });
    assert.deepEqual(calls.getCreditBalance, []);
  });

  test("returns the balance and the Stripe customer id when include_credits is true", async () => {
    behaviour.creditBalance = 987;
    storeRow(
      accountKeyRow({
        key: GRANTED_KEY,
        userId: "user_42",
        stripeCustomerId: "cus_42",
      }),
    );
    const { POST } = await loadValidateRoute();

    const response = await POST(
      postRequest(VALIDATE_PATH, {
        license_key: GRANTED_KEY,
        include_credits: true,
      }),
    );

    assert.equal(response.status, 200);
    assert.deepEqual(await readJson(response), {
      valid: true,
      credits: 987,
      stripe_customer_id: "cus_42",
    });
    // The balance belongs to the key's owner, not to the key.
    assert.deepEqual(calls.getCreditBalance, ["user_42"]);
  });

  describe("credit_pool_id (#2026)", () => {
    const POOL_SECRET = "test-pool-secret-0123456789abcdef0123456789";
    const realPoolSecret = process.env.CREDIT_POOL_ID_SECRET;

    afterEach(() => {
      if (realPoolSecret === undefined) delete process.env.CREDIT_POOL_ID_SECRET;
      else process.env.CREDIT_POOL_ID_SECRET = realPoolSecret;
    });

    async function poolIdFor(key: string): Promise<unknown> {
      const { POST } = await loadValidateRoute();
      const response = await POST(
        postRequest(VALIDATE_PATH, { license_key: key, include_credits: true }),
      );
      assert.equal(response.status, 200);
      return (await readJson(response)).credit_pool_id;
    }

    test("is the same for every key one user holds, and differs across users", async () => {
      process.env.CREDIT_POOL_ID_SECRET = POOL_SECRET;
      storeRow(accountKeyRow({ key: GRANTED_KEY, id: "row_a", userId: "user_42" }));
      storeRow(accountKeyRow({ key: "HW-TEST-0000-0002", id: "row_b", userId: "user_42" }));
      storeRow(accountKeyRow({ key: "HW-TEST-0000-0003", id: "row_c", userId: "user_43" }));

      const first = await poolIdFor(GRANTED_KEY);
      const second = await poolIdFor("HW-TEST-0000-0002");
      const other = await poolIdFor("HW-TEST-0000-0003");

      assert.match(String(first), /^[0-9a-f]{64}$/);
      assert.equal(second, first);
      assert.notEqual(other, first);
      // Opaque: the raw user id never leaves the site.
      assert.ok(!String(first).includes("user_42"));
    });

    test("is absent when CREDIT_POOL_ID_SECRET is unset", async () => {
      delete process.env.CREDIT_POOL_ID_SECRET;
      storeRow(accountKeyRow({ key: GRANTED_KEY, userId: "user_42" }));
      const { POST } = await loadValidateRoute();

      const response = await POST(
        postRequest(VALIDATE_PATH, { license_key: GRANTED_KEY, include_credits: true }),
      );

      assert.ok(!("credit_pool_id" in (await readJson(response))));
    });

    test("is never sent without include_credits", async () => {
      process.env.CREDIT_POOL_ID_SECRET = POOL_SECRET;
      storeRow(accountKeyRow({ key: GRANTED_KEY, userId: "user_42" }));
      const { POST } = await loadValidateRoute();

      const response = await POST(postRequest(VALIDATE_PATH, { license_key: GRANTED_KEY }));

      assert.deepEqual(await readJson(response), { valid: true });
    });
  });

  test("normalises a missing stripe_customer_id to null, and always sends the field", async () => {
    // The Cloud reads this field to bill against. A blank customer id is not a
    // customer id, so both a null column and a legacy empty string must come
    // back as JSON null — and the key must be present either way, so a reader
    // can tell "no customer" from "field not sent".
    for (const stored of [null, ""]) {
      resetHarness();
      storeRow(
        accountKeyRow({ key: GRANTED_KEY, stripeCustomerId: stored }),
      );
      const { POST } = await loadValidateRoute();

      const response = await POST(
        postRequest(VALIDATE_PATH, {
          license_key: GRANTED_KEY,
          include_credits: true,
        }),
      );
      const body = await readJson(response);

      assert.ok("stripe_customer_id" in body, `stored ${JSON.stringify(stored)}`);
      assert.equal(body.stripe_customer_id, null);
    }
  });

  test("treats a truthy non-boolean include_credits as absent", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    const { POST } = await loadValidateRoute();

    const response = await POST(
      postRequest(VALIDATE_PATH, {
        license_key: GRANTED_KEY,
        include_credits: "true",
      }),
    );

    assert.deepEqual(await readJson(response), { valid: true });
    assert.deepEqual(calls.getCreditBalance, []);
  });

  test("records the device when device_id is sent", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY, id: "key_row_9" }));
    const { POST } = await loadValidateRoute();

    await POST(
      postRequest(VALIDATE_PATH, {
        license_key: GRANTED_KEY,
        device_id: "device-abc",
        device_name: "Studio Mac",
      }),
    );

    assert.deepEqual(calls.upsertDeviceValidation, [
      {
        licenseKeyId: "key_row_9",
        deviceId: "device-abc",
        deviceName: "Studio Mac",
      },
    ]);
  });

  test("limits device names to 255 Unicode characters without shortening device ids", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    const deviceId = "d".repeat(300);
    for (const [path, route, prefix] of [
      [VALIDATE_PATH, await loadValidateRoute(), "a".repeat(255)],
      ["/api/account/validate", await loadAccountValidateRoute(), "a".repeat(254) + "💻"],
    ] as const) {
      const response = await route.POST(
        postRequest(path, {
          license_key: GRANTED_KEY,
          device_id: deviceId,
          device_name: prefix + "y".repeat(10_000),
        }),
      );

      assert.equal(response.status, 200);
      assert.deepEqual(await readJson(response), { valid: true });
      const recorded = calls.upsertDeviceValidation.pop();
      assert.equal(recorded?.deviceId, deviceId);
      assert.equal(recorded?.deviceName, prefix);
    }
  });

  test("records the device with no name when device_name is not a string", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY, id: "key_row_9" }));
    const { POST } = await loadValidateRoute();

    await POST(
      postRequest(VALIDATE_PATH, {
        license_key: GRANTED_KEY,
        device_id: "device-abc",
        device_name: 7,
      }),
    );

    assert.deepEqual(calls.upsertDeviceValidation, [
      {
        licenseKeyId: "key_row_9",
        deviceId: "device-abc",
        deviceName: undefined,
      },
    ]);
  });

  test("does not record a device when device_id is absent", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    const { POST } = await loadValidateRoute();

    await POST(
      postRequest(VALIDATE_PATH, {
        license_key: GRANTED_KEY,
        device_name: "Studio Mac",
      }),
    );

    assert.deepEqual(calls.upsertDeviceValidation, []);
  });

  test("still validates when device tracking fails", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    behaviour.deviceTrackingError = new Error("device_validations is down");
    const { POST } = await loadValidateRoute();

    const response = await POST(
      postRequest(VALIDATE_PATH, {
        license_key: GRANTED_KEY,
        device_id: "device-abc",
      }),
    );

    // Tracking is for fair-usage monitoring only. It must never cost a paying
    // customer their license.
    assert.equal(response.status, 200);
    assert.deepEqual(await readJson(response), { valid: true });
  });

  test("fails closed when the lookup itself throws", async () => {
    behaviour.lookupError = new Error("connection terminated unexpectedly");
    const { POST } = await loadValidateRoute();

    const response = await POST(
      postRequest(VALIDATE_PATH, { license_key: GRANTED_KEY }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 500);
    assert.equal(body.valid, false);
    // Not a verdict — we never established the license's state.
    assert.equal(body.reason, "lookup_failed");
  });

  test("probe_only answers from the stored row without writing anything", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    const { POST } = await loadValidateRoute();

    const response = await POST(
      postRequest(VALIDATE_PATH, {
        license_key: GRANTED_KEY,
        probe_only: true,
        device_id: "device-abc",
        include_credits: true,
      }),
    );

    assert.equal(response.status, 200);
    // The probe is the Test button in the app. It reports the verdict only: no
    // device row, no balance read, no credits in the reply.
    assert.deepEqual(await readJson(response), { valid: true });
    assert.deepEqual(calls.upsertDeviceValidation, []);
    assert.deepEqual(calls.getCreditBalance, []);
  });

  test("probe_only rejects an unknown key with the same verdict as a full check", async () => {
    const { POST } = await loadValidateRoute();

    const response = await POST(
      postRequest(VALIDATE_PATH, {
        license_key: "HW-TEST-NOPE-0000",
        probe_only: true,
      }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.valid, false);
    assert.equal(body.reason, "not_entitled");
    assert.deepEqual(calls.upsertDeviceValidation, []);
  });

  test("probe_only rejects a key whose status is not granted", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY, status: "revoked" }));
    const { POST } = await loadValidateRoute();

    const response = await POST(
      postRequest(VALIDATE_PATH, {
        license_key: GRANTED_KEY,
        probe_only: true,
      }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.error, "License is revoked");
    assert.equal(body.reason, "not_entitled");
  });

  test("treats a truthy non-boolean probe_only as absent, so the full path runs", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY, id: "key_row_9" }));
    const { POST } = await loadValidateRoute();

    await POST(
      postRequest(VALIDATE_PATH, {
        license_key: GRANTED_KEY,
        probe_only: "yes",
        device_id: "device-abc",
      }),
    );

    assert.equal(calls.upsertDeviceValidation.length, 1);
  });

  test("every invalid reply carries a reason", async () => {
    const { POST } = await loadValidateRoute();

    const cases: Array<() => Promise<Response>> = [
      // Rate limited.
      async () => {
        behaviour.rateLimitSuccess = false;
        return POST(postRequest(VALIDATE_PATH, { license_key: GRANTED_KEY }));
      },
      // Unparseable body.
      async () => POST(postRequest(VALIDATE_PATH, "{")),
      // Missing key.
      async () => POST(postRequest(VALIDATE_PATH, {})),
      // Unknown key.
      async () => POST(postRequest(VALIDATE_PATH, { license_key: "HW-X" })),
      // Lookup fault.
      async () => {
        behaviour.lookupError = new Error("down");
        return POST(postRequest(VALIDATE_PATH, { license_key: GRANTED_KEY }));
      },
    ];

    const allowed = new Set(["not_entitled", "lookup_failed", "bad_request"]);
    for (let index = 0; index < cases.length; index += 1) {
      resetHarness();
      const body = await readJson(await cases[index]!());

      assert.equal(body.valid, false, `case ${index}`);
      assert.ok(
        typeof body.reason === "string" && allowed.has(body.reason),
        `case ${index} reason was ${String(body.reason)}`,
      );
    }
  });
});

describe("POST /api/license/activate", () => {
  test("answers a granted key with a fresh activation id", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    const { POST } = await loadActivateRoute();

    const first = await readJson(
      await POST(postRequest(ACTIVATE_PATH, { license_key: GRANTED_KEY })),
    );
    const second = await readJson(
      await POST(postRequest(ACTIVATE_PATH, { license_key: GRANTED_KEY })),
    );

    assert.equal(first.valid, true);
    assert.match(
      String(first.activation_id),
      /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/,
    );
    assert.notEqual(first.activation_id, second.activation_id);
  });

  test("fails closed for a key whose status is not granted", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY, status: "revoked" }));
    const { POST } = await loadActivateRoute();

    const response = await POST(
      postRequest(ACTIVATE_PATH, { license_key: GRANTED_KEY }),
    );
    const body = await readJson(response);

    // An old macOS build treats this reply as authoritative, so a revoked key
    // must not come back with an activation id.
    assert.equal(response.status, 400);
    assert.equal(body.valid, false);
    assert.equal(body.reason, "not_entitled");
    assert.ok(!("activation_id" in body));
  });

  test("rejects an empty or whitespace-only key as required without a lookup (#2080)", async () => {
    for (const [load, path] of [
      [loadActivateRoute, ACTIVATE_PATH],
      [loadAccountActivateRoute, "/api/account/activate"],
    ] as const) {
      const { POST } = await load();
      for (const license_key of ["", "   ", " \t\n "]) {
        const response = await POST(postRequest(path, { license_key }));
        const body = await readJson(response);

        assert.deepEqual(
          { status: response.status, reason: body.reason, error: body.error },
          { status: 400, reason: "bad_request", error: "License key is required" },
          `${path} ${JSON.stringify(license_key)}`,
        );
        assert.ok(!("activation_id" in body));
      }
    }
    assert.deepEqual(calls.findAccountByKey, []);
  });

  test("activates a granted key sent with surrounding whitespace", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    const { POST } = await loadActivateRoute();

    const body = await readJson(
      await POST(postRequest(ACTIVATE_PATH, { license_key: ` ${GRANTED_KEY} ` })),
    );

    assert.equal(body.valid, true);
    assert.ok(typeof body.activation_id === "string");
  });

  test("fails closed for a key the database does not hold", async () => {
    const { POST } = await loadActivateRoute();

    const response = await POST(
      postRequest(ACTIVATE_PATH, { license_key: "HW-TEST-NOPE-0000" }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.valid, false);
    assert.equal(body.reason, "not_entitled");
    assert.ok(!("activation_id" in body));
  });

  test("rejects a rate-limited caller before it touches the database", async () => {
    behaviour.rateLimitSuccess = false;
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    const { POST } = await loadActivateRoute();

    const response = await POST(
      postRequest(ACTIVATE_PATH, { license_key: GRANTED_KEY }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 429);
    assert.equal(body.reason, "lookup_failed");
    assert.deepEqual(calls.findAccountByKey, []);
  });

  test("rejects a malformed body and a missing key", async () => {
    const { POST } = await loadActivateRoute();

    const unparseable = await POST(postRequest(ACTIVATE_PATH, "{nope"));
    assert.equal(unparseable.status, 400);
    assert.equal((await readJson(unparseable)).reason, "bad_request");

    const missing = await POST(postRequest(ACTIVATE_PATH, { license_key: 9 }));
    assert.equal(missing.status, 400);
    assert.equal((await readJson(missing)).reason, "bad_request");

    assert.deepEqual(calls.findAccountByKey, []);
  });

  test("fails closed when the lookup throws", async () => {
    behaviour.lookupError = new Error("connection terminated unexpectedly");
    const { POST } = await loadActivateRoute();

    const response = await POST(
      postRequest(ACTIVATE_PATH, { license_key: GRANTED_KEY }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 500);
    assert.equal(body.valid, false);
    assert.equal(body.reason, "lookup_failed");
    assert.ok(!("activation_id" in body));
  });
});

describe("POST /api/license/deactivate", () => {
  test("accepts a well-formed request without touching the database", async () => {
    const { POST } = await loadDeactivateRoute();

    const response = await POST(
      postRequest(DEACTIVATE_PATH, { license_key: GRANTED_KEY }),
    );

    assert.equal(response.status, 200);
    assert.deepEqual(await readJson(response), {
      success: true,
      message: "License deactivated successfully",
    });
    // The endpoint is a stub: deactivation is local to the app now.
    assert.deepEqual(calls.findAccountByKey, []);
    assert.deepEqual(calls.rateLimit, []);
  });

  test("rejects a body that is not JSON", async () => {
    const { POST } = await loadDeactivateRoute();

    const response = await POST(postRequest(DEACTIVATE_PATH, "{"));

    assert.equal(response.status, 400);
    assert.deepEqual(await readJson(response), {
      success: false,
      error: "Invalid request body",
      code: "invalid_json",
      docs: "https://hyperwhisper.com/docs/cloud-errors#invalid_json",
    });
  });

  test("rejects an absent, empty, whitespace-only or non-string license_key", async () => {
    const { POST } = await loadDeactivateRoute();

    for (const body of [
      {},
      { license_key: "" },
      { license_key: "   " },
      { license_key: " \t\n" },
      { license_key: 5 },
      [],
    ]) {
      const response = await POST(postRequest(DEACTIVATE_PATH, body));

      assert.equal(response.status, 400, JSON.stringify(body));
      assert.deepEqual(await readJson(response), {
        success: false,
        error: "License key is required",
        code: "license_key_required",
        docs: "https://hyperwhisper.com/docs/cloud-errors#license_key_required",
      });
    }
  });
});

describe("/api/account/* is the same handler as /api/license/*", () => {
  test("each account route re-exports the license handler itself", async () => {
    // The canonical /api/account/* paths must not drift from the installed
    // apps' /api/license/* paths. Identity is the only check that stays true
    // when either handler changes.
    const pairs: Array<[Promise<{ POST: unknown }>, Promise<{ POST: unknown }>]> =
      [
        [loadAccountValidateRoute(), loadValidateRoute()],
        [loadAccountActivateRoute(), loadActivateRoute()],
        [loadAccountDeactivateRoute(), loadDeactivateRoute()],
      ];

    for (const [accountRoute, licenseRoute] of pairs) {
      const account = await accountRoute;
      const license = await licenseRoute;
      assert.equal(account.POST, license.POST);
    }
  });

  test("the account validate path enforces entitlement too", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY, status: "revoked" }));
    const { POST } = await loadAccountValidateRoute();

    const response = await POST(
      postRequest("/api/account/validate", { license_key: GRANTED_KEY }),
    );
    const body = await readJson(response);

    assert.equal(response.status, 400);
    assert.equal(body.valid, false);
    assert.equal(body.reason, "not_entitled");
  });
});

describe("a DrizzleQueryError's bound params never reach the log (#1049)", () => {
  /** Nothing logged carries the fixture's address or key, and the SQLSTATE is kept. */
  function assertLogRedacted(): void {
    assert.deepEqual(leakyLines(logLines), []);
    assert.ok(logLines.some((line) => line.includes(SESSION_INDEX)), logLines.join("\n"));
  }

  beforeEach(() => {
    logLines.length = 0;
  });

  test("validate: a failed lookup answers lookup_failed and logs it redacted", async () => {
    behaviour.lookupError = leakyDbError();
    const { POST } = await loadValidateRoute();

    const response = await POST(postRequest(VALIDATE_PATH, { license_key: GRANTED_KEY }));

    assert.equal(response.status, 500);
    assert.equal((await readJson(response)).reason, "lookup_failed");
    assertLogRedacted();
  });

  test("validate: a failed device-tracking write still validates and logs it redacted", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    behaviour.deviceTrackingError = leakyDbError();
    const { POST } = await loadValidateRoute();

    const response = await POST(
      postRequest(VALIDATE_PATH, { license_key: GRANTED_KEY, device_id: "device-abc" }),
    );

    assert.equal(response.status, 200);
    assertLogRedacted();
  });

  test("activate: a failed lookup answers lookup_failed and logs it redacted", async () => {
    behaviour.lookupError = leakyDbError();
    const { POST } = await loadActivateRoute();

    const response = await POST(postRequest(ACTIVATE_PATH, { license_key: GRANTED_KEY }));

    assert.equal(response.status, 500);
    assert.equal((await readJson(response)).reason, "lookup_failed");
    assertLogRedacted();
  });
});

describe("an unparseable request is logged without its contents (#719)", () => {
  /**
   * A made-up key, sent unquoted so the JSON does not parse. V8's SyntaxError
   * message quotes the input around the fault, so part of this key is IN the
   * parser's message: logging the error object or its message would leak it.
   */
  const SECRET = "HW-7Q2Z-K9X4";
  const MALFORMED = `{"license_key":${SECRET}}`;

  /** Every 4-character piece of the secret, so a partial quote is caught too. */
  const fragments = Array.from(
    { length: SECRET.length - 3 },
    (_, i) => SECRET.slice(i, i + 4),
  );

  function rawRequest(path: string): ReturnType<typeof postRequest> {
    return postRequest(path, MALFORMED, {
      "content-length": String(Buffer.byteLength(MALFORMED, "utf8")),
    });
  }

  /** Exactly one line, naming the failure, and no piece of the secret in it. */
  function assertOneRedactedLine(label: string): void {
    assert.equal(logLines.length, 1, logLines.join("\n"));
    const [line] = logLines;
    assert.ok(line.includes(`${label}: request JSON did not parse`), line);
    assert.ok(line.includes("SyntaxError"), line);
    assert.ok(line.includes("application/json"), line);
    assert.ok(line.includes(`contentLength: '${MALFORMED.length}'`), line);
    for (const piece of fragments) {
      assert.ok(!line.includes(piece), `logged "${piece}": ${line}`);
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
    ["License validate", VALIDATE_PATH, loadValidateRoute],
    ["License validate", "/api/account/validate", loadAccountValidateRoute],
    ["License activate", ACTIVATE_PATH, loadActivateRoute],
    ["License activate", "/api/account/activate", loadAccountActivateRoute],
  ] as const) {
    test(`${path}: same bad_request 400, one redacted log line`, async () => {
      const { POST } = await load();

      const response = await POST(rawRequest(path));

      assert.equal(response.status, 400);
      assert.deepEqual(await readJson(response), {
        valid: false,
        error: "Invalid request body",
        code: "invalid_json",
        docs: "https://hyperwhisper.com/docs/cloud-errors#invalid_json",
        reason: "bad_request",
      });
      assert.deepEqual(calls.findAccountByKey, []);
      assertOneRedactedLine(label);
    });
  }

  for (const [path, load] of [
    [DEACTIVATE_PATH, loadDeactivateRoute],
    ["/api/account/deactivate", loadAccountDeactivateRoute],
  ] as const) {
    test(`${path}: same 400 body, one redacted log line`, async () => {
      const { POST } = await load();

      const response = await POST(rawRequest(path));

      assert.equal(response.status, 400);
      assert.deepEqual(await readJson(response), {
        success: false,
        error: "Invalid request body",
        code: "invalid_json",
        docs: "https://hyperwhisper.com/docs/cloud-errors#invalid_json",
      });
      assertOneRedactedLine("License deactivate");
    });
  }
});

describe("the licence routes fail open when the rate limiter is down (#2058)", () => {
  // `lib/rate-limit-gate.ts` is the one fail-open policy for every site
  // limiter. Before #2058 these two routes awaited `limit()` bare, so an
  // limiter outage escaped the handler and the previous router answered a bare 500 with no
  // JSON body and no `reason`.
  const LIMITER_DOWN = (): TypeError =>
    // The message quotes the caller's address, as a limiter error can; the
    // warning must carry only the class name.
    new TypeError("fetch failed: EVALSHA rl:203.0.113.7");

  const routes = [
    { path: ACTIVATE_PATH, load: loadActivateRoute },
    { path: "/api/account/activate", load: loadAccountActivateRoute },
    { path: VALIDATE_PATH, load: loadValidateRoute },
    { path: "/api/account/validate", load: loadAccountValidateRoute },
  ];

  for (const { path, load } of routes) {
    test(`${path} still answers a granted key`, async () => {
      behaviour.rateLimitError = LIMITER_DOWN();
      storeRow(accountKeyRow({ key: GRANTED_KEY }));
      const { POST } = await load();

      const response = await POST(
        postRequest(
          path,
          { license_key: GRANTED_KEY },
          { "cf-connecting-ip": "203.0.113.7" },
        ),
      );
      const body = await readJson(response);

      assert.equal(response.status, 200);
      assert.equal(body.valid, true);
      assert.deepEqual(calls.rateLimit, ["203.0.113.7"]);
      assert.deepEqual(calls.findAccountByKey, [GRANTED_KEY]);
      assert.equal(warnLines.length, 1, warnLines.join("\n"));
      assert.match(warnLines[0], /failing open: TypeError$/);
      assert.ok(!warnLines[0].includes("203.0.113.7"), warnLines[0]);
    });

    test(`${path} still gives an unknown key its reasoned verdict`, async () => {
      behaviour.rateLimitError = LIMITER_DOWN();
      const { POST } = await load();

      const response = await POST(
        postRequest(path, { license_key: "HW-TEST-NOPE-0000" }),
      );
      const body = await readJson(response);

      // The key check still runs and fails closed: an outage is never a pass.
      assert.equal(response.status, 400);
      assert.equal(body.valid, false);
      assert.equal(body.reason, "not_entitled");
    });
  }
});

describe("a key containing a NUL byte is a bad request, not a server fault (#2079)", () => {
  /** What Postgres does with 0x00 in a text parameter (SQLSTATE 22021). */
  function postgresRefusesNul(): Error {
    return Object.assign(
      new Error('invalid byte sequence for encoding "UTF8": 0x00'),
      { code: "22021" },
    );
  }

  const cases = [
    { name: "validate", path: VALIDATE_PATH, load: loadValidateRoute, extra: {} },
    {
      name: "validate probe_only",
      path: VALIDATE_PATH,
      load: loadValidateRoute,
      extra: { probe_only: true },
    },
    { name: "activate", path: ACTIVATE_PATH, load: loadActivateRoute, extra: {} },
  ];

  for (const { name, path, load, extra } of cases) {
    test(`${name}: answers 400 bad_request and never queries the database`, async () => {
      behaviour.lookupError = postgresRefusesNul();
      const { POST } = await load();

      const response = await POST(
        postRequest(path, { license_key: "HW-AAAA-BBBB-CCCC-DD\0D", ...extra }),
      );
      const body = await readJson(response);

      assert.equal(response.status, 400);
      assert.deepEqual(body, {
        valid: false,
        error: "Invalid license key",
        code: "invalid_license_key",
        docs: "https://hyperwhisper.com/docs/cloud-errors#invalid_license_key",
        reason: "bad_request",
      });
      assert.deepEqual(calls.findAccountByKey, []);
    });
  }

  test("a real database fault is still a 500 lookup_failed", async () => {
    behaviour.lookupError = postgresRefusesNul();
    const { POST } = await loadValidateRoute();

    const response = await POST(
      postRequest(VALIDATE_PATH, { license_key: GRANTED_KEY }),
    );

    assert.equal(response.status, 500);
    assert.equal((await readJson(response)).reason, "lookup_failed");
  });
});

describe("a NUL byte in a device field never reaches the device write (#2688)", () => {
  test("validate: a NUL device_id skips tracking and still answers 200", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY }));
    const { POST } = await loadValidateRoute();
    logLines.length = 0;
    warnLines.length = 0;

    const response = await POST(
      postRequest(VALIDATE_PATH, {
        license_key: GRANTED_KEY,
        device_id: "device-abc\0",
        device_name: "Studio Mac",
      }),
    );

    assert.equal(response.status, 200);
    assert.deepEqual(await readJson(response), { valid: true });
    assert.deepEqual(calls.upsertDeviceValidation, []);
    assert.deepEqual(
      logLines.filter((line) => line.includes("Device tracking error")),
      [],
    );
    assert.ok(
      warnLines.some((line) => line.includes("device_id contains NUL")),
      warnLines.join("\n"),
    );
  });

  test("validate: a NUL device_name records the device with the NUL as a space", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY, id: "key_row_9" }));
    const { POST } = await loadValidateRoute();

    const response = await POST(
      postRequest(VALIDATE_PATH, {
        license_key: GRANTED_KEY,
        device_id: "device-abc",
        device_name: "Studio\0Mac",
      }),
    );

    assert.equal(response.status, 200);
    assert.deepEqual(calls.upsertDeviceValidation, [
      { licenseKeyId: "key_row_9", deviceId: "device-abc", deviceName: "Studio Mac" },
    ]);
  });

  test("validate: a device_name of only NULs records the device with an empty name", async () => {
    storeRow(accountKeyRow({ key: GRANTED_KEY, id: "key_row_9" }));
    const { POST } = await loadValidateRoute();

    const response = await POST(
      postRequest(VALIDATE_PATH, {
        license_key: GRANTED_KEY,
        device_id: "device-abc",
        device_name: "\0\0",
      }),
    );

    assert.equal(response.status, 200);
    assert.deepEqual(calls.upsertDeviceValidation, [
      { licenseKeyId: "key_row_9", deviceId: "device-abc", deviceName: "" },
    ]);
  });

  test("validate: a rejected key with a NUL device_id logs no device warning", async () => {
    const { POST } = await loadValidateRoute();
    warnLines.length = 0;

    const response = await POST(
      postRequest(VALIDATE_PATH, {
        license_key: "HW-NOPE-NOPE-NOPE-NOPE",
        device_id: "device-abc\0",
      }),
    );

    assert.notEqual(response.status, 200);
    assert.deepEqual(
      warnLines.filter((line) => line.includes("device_id contains NUL")),
      [],
    );
  });
});
