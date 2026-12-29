/**
 * Behaviour of the two Account Key read routes. See
 * `license-read-routes-harness.ts` for how the database and Better Auth are
 * replaced at the module boundary.
 *
 * What these tests hold in place:
 *
 * - the profile never carries a full key;
 * - credits are POOLED per account, so two keys on one user report that one
 *   balance and `totalCredits` counts it ONCE;
 * - the `x-internal-secret` gate and the session gate both run before the
 *   database is touched.
 */
import assert from "node:assert/strict";
import test from "node:test";

import {
  accountKeyRow,
  behaviour,
  calls,
  customerGet,
  internalPost,
  loadCustomerProfileRoute,
  loadGrantedEmailsRoute,
  resetHarness,
  logLines,
  restoreRouteLogging,
  silenceRouteLogging,
} from "./license-read-routes-harness";
import { LEAKY_EMAIL, leakyDbError, leakyLines, SESSION_INDEX } from "./db-error-fixture";

test.before(() => {
  silenceRouteLogging();
});

test.after(() => {
  restoreRouteLogging();
});

test.beforeEach(() => {
  resetHarness();
});

async function readJson(response: Response): Promise<unknown> {
  return response.json();
}

// ---------------------------------------------------------------------------
// POST /api/internal/granted-emails
// ---------------------------------------------------------------------------

test("granted-emails returns the distinct email list", async () => {
  behaviour.grantedEmails = ["one@example.com", "two@example.com"];
  const { POST } = await loadGrantedEmailsRoute();

  const response = await POST(internalPost("/api/internal/granted-emails", {}));

  assert.equal(response.status, 200);
  assert.deepEqual(await readJson(response), {
    emails: ["one@example.com", "two@example.com"],
  });
  assert.equal(calls.getGrantedEmails, 1);
});

test("granted-emails rejects a missing secret without reading the database", async () => {
  const { POST } = await loadGrantedEmailsRoute();

  const response = await POST(
    internalPost("/api/internal/granted-emails", {}, {}),
  );

  assert.equal(response.status, 401);
  assert.deepEqual(await readJson(response), { error: "Unauthorized" });
  assert.equal(calls.getGrantedEmails, 0);
});

test("granted-emails answers 500 when the read fails", async () => {
  behaviour.grantedEmailsError = new Error("connection reset");
  const { POST } = await loadGrantedEmailsRoute();

  const response = await POST(internalPost("/api/internal/granted-emails", {}));

  assert.equal(response.status, 500);
  assert.deepEqual(await readJson(response), { error: "Internal server error" });
});

// ---------------------------------------------------------------------------
// GET /api/customer/profile
// ---------------------------------------------------------------------------

/** A session proven by the magic link. */
const EMAIL_SESSION = { signInMethod: "email" };

test("profile never carries a full key, whatever the session", async () => {
  const own = "HW-LIVE-0000-0001-WXYZ";
  const other = "HW-REST-0000-0002-WXYZ";

  behaviour.keysByEmail = [
    accountKeyRow({ id: "row_1", key: own, polarCustomerId: "polar_1" }),
    accountKeyRow({ id: "row_2", key: other, polarCustomerId: "polar_1" }),
  ];
  const { GET } = await loadCustomerProfileRoute();

  for (const [session, expected] of [
    [{ signInMethod: "account_key", signInLicenseId: "row_1" }, ["HW-LIVE…", "HW-REST…"]],
    [{ signInMethod: "account_key", signInLicenseId: null }, ["HW-LIVE…", "HW-REST…"]],
    [{ signInMethod: null, signInLicenseId: null }, ["HW-LIVE…", "HW-REST…"]],
  ] as const) {
    behaviour.session = { user: { id: "user_1", email: "buyer@example.com" }, session };
    const body = (await readJson(await GET(customerGet()))) as {
      licenses: Array<Record<string, unknown>>;
    };

    assert.deepEqual(body.licenses.map((l) => l.key), expected);
    assert.deepEqual(body.licenses.map((l) => l.masked), [true, true]);
    assert.deepEqual(body.licenses.map((l) => l.stripe_customer_id), [null, null]);
    assert.deepEqual(body.licenses.map((l) => l.polar_customer_id), [null, null]);
  }
});

test("profile rejects a signed-out caller without reading the database", async () => {
  behaviour.session = null;
  const { GET } = await loadCustomerProfileRoute();

  const response = await GET(customerGet());

  assert.equal(response.status, 401);
  assert.deepEqual(await readJson(response), { error: "Unauthorized" });
  assert.deepEqual(calls.getAccountKeysByEmail, []);
});

test("profile counts a pooled balance once across two keys", async () => {
  // The bug this holds shut: summing per license would report 1200 for an
  // account that holds 600.
  behaviour.session = { user: { id: "user_1", email: "Buyer@Example.com" }, session: EMAIL_SESSION };
  behaviour.keysByEmail = [
    accountKeyRow({ id: "row_2", key: "HW-LIVE-0000-0002", userId: "user_1" }),
    accountKeyRow({ id: "row_1", key: "HW-LIVE-0000-0001", userId: "user_1" }),
  ];
  behaviour.balances = new Map([["user_1", 600]]);
  const { GET } = await loadCustomerProfileRoute();

  const response = await GET(customerGet());
  const body = (await readJson(response)) as {
    totalCredits: number;
    licenses: { credits: number }[];
  };

  assert.equal(body.totalCredits, 600);
  assert.deepEqual(body.licenses.map((l) => l.credits), [600, 600]);
});

test("profile adds up the balances of two distinct accounts", async () => {
  behaviour.session = { user: { id: "user_1", email: "buyer@example.com" }, session: EMAIL_SESSION };
  behaviour.keysByEmail = [
    accountKeyRow({ id: "row_2", key: "HW-LIVE-0000-0002", userId: "user_2" }),
    accountKeyRow({ id: "row_1", key: "HW-LIVE-0000-0001", userId: "user_1" }),
  ];
  behaviour.balances = new Map([
    ["user_1", 100],
    ["user_2", 250],
  ]);
  const { GET } = await loadCustomerProfileRoute();

  const response = await GET(customerGet());
  const body = (await readJson(response)) as {
    totalCredits: number;
    licenses: { credits: number }[];
  };

  assert.equal(body.totalCredits, 350);
  assert.deepEqual(body.licenses.map((l) => l.credits), [250, 100]);
});

test("profile returns the whole license shape the account page reads", async () => {
  behaviour.session = { user: { id: "user_1", email: "buyer@example.com" }, session: EMAIL_SESSION };
  behaviour.keysByEmail = [
    accountKeyRow({
      id: "row_1",
      key: "HW-LIVE-0000-0001",
      status: "granted",
      stripeCustomerId: "cus_made_up",
      polarCustomerId: null,
    }),
  ];
  behaviour.balances = new Map([["user_1", 42]]);
  const { GET } = await loadCustomerProfileRoute();

  const response = await GET(customerGet());

  assert.deepEqual(await readJson(response), {
    user: { id: "user_1", email: "buyer@example.com" },
    licenses: [
      {
        id: "row_1",
        key: "HW-LI…",
        masked: true,
        status: "granted",
        created_at: "2026-01-01T00:00:00.000Z",
        stripe_customer_id: "cus_made_up",
        polar_customer_id: null,
        credits: 42,
      },
    ],
    totalCredits: 42,
  });
});

test("profile lowercases the session email before the lookup", async () => {
  behaviour.session = { user: { id: "user_1", email: "Buyer@Example.COM" }, session: EMAIL_SESSION };
  const { GET } = await loadCustomerProfileRoute();

  await GET(customerGet());

  assert.deepEqual(calls.getAccountKeysByEmail, ["buyer@example.com"]);
});

test("profile survives a session with no email", async () => {
  behaviour.session = { user: { id: "user_1", email: null }, session: EMAIL_SESSION };
  const { GET } = await loadCustomerProfileRoute();

  const response = await GET(customerGet());
  const body = (await readJson(response)) as {
    licenses: unknown[];
    totalCredits: number;
  };

  assert.equal(response.status, 200);
  assert.deepEqual(calls.getAccountKeysByEmail, [""]);
  assert.deepEqual(body.licenses, []);
  assert.equal(body.totalCredits, 0);
});

test("profile answers 500 when the read fails", async () => {
  behaviour.session = { user: { id: "user_1", email: "buyer@example.com" }, session: EMAIL_SESSION };
  behaviour.lookupError = new Error("connection reset");
  const { GET } = await loadCustomerProfileRoute();

  const response = await GET(customerGet());

  assert.equal(response.status, 500);
  assert.deepEqual(await readJson(response), { error: "Internal server error" });
});

// ---------------------------------------------------------------------------
// #1049: a DrizzleQueryError (SQL + bound email and licence key) stays out of
// the log line and the body on every route above that logs a fault.
// ---------------------------------------------------------------------------

/** Nothing leaks, and the redacted diagnosis (the constraint) is still logged. */
async function assertRedacted500(response: Response): Promise<void> {
  const text = await response.text();
  assert.equal(response.status, 500);
  assert.deepEqual(JSON.parse(text), { error: "Internal server error" });
  assert.deepEqual(leakyLines([text]), [], text);
  assert.deepEqual(leakyLines(logLines), [], logLines.join("\n"));
  assert.ok(logLines.some((line) => line.includes(SESSION_INDEX)), logLines.join("\n"));
}

test("profile logs a failed read redacted (#1049)", async () => {
  logLines.length = 0;
  behaviour.session = { user: { id: "user_1", email: LEAKY_EMAIL }, session: EMAIL_SESSION };
  behaviour.lookupError = leakyDbError();
  const { GET } = await loadCustomerProfileRoute();

  await assertRedacted500(await GET(customerGet()));
});
