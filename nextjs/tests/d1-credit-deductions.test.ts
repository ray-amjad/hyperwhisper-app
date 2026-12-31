import "./d1-only";
import assert from "node:assert/strict";
import { before, beforeEach, test } from "node:test";

import { eq, sql } from "drizzle-orm";

import { db, loadDbLayer, resetDatabase, seedGrant, seedUser } from "./credit-ledger-harness";
import { moduleMock, moduleUrl } from "./module-mock";
import { accountKeys } from "../src/db/schema";

const secret = crypto.randomUUID();
const headers = { "x-internal-secret": secret };
const allow = { limit: async () => ({ success: true, reset: Date.now() }) };

moduleMock.module(moduleUrl("../src/env/server.mjs"), {
  namedExports: { env: { HYPERWHISPER_INTERNAL_SECRET: secret } },
});
moduleMock.module(moduleUrl("../lib/rate-limit.ts"), {
  namedExports: {
    licenseCreditsRateLimiter: allow,
    licenseValidateCloudRateLimiter: allow,
    licenseValidateRateLimiter: allow,
  },
});

let ledger: Awaited<ReturnType<typeof loadDbLayer>>;
let credits: typeof import("../src/server/http/api/license/credits/route");
let validate: typeof import("../src/server/http/api/license/validate/route");
const owner = { userId: "owner", email: "owner@example.test" };
const key = "original";
const id = crypto.randomUUID();

before(async () => {
  ledger = await loadDbLayer();
  credits = await import("../src/server/http/api/license/credits/route");
  validate = await import("../src/server/http/api/license/validate/route");
});

beforeEach(async () => {
  await resetDatabase();
  await db.execute(sql`DELETE FROM credit_deductions`);
  await seedUser(owner.userId);
  await db.insert(accountKeys).values({ ...owner, key, id });
});

function post(body: object, auth = {}) {
  return credits.POST(new Request("https://example.test/api/license/credits", {
    method: "POST", headers: auth, body: JSON.stringify(body),
  }));
}

function admit(auth: Record<string, string> = headers) {
  return validate.POST(new Request("https://example.test/api/license/validate", {
    method: "POST", headers: auth, body: JSON.stringify({ license_key: key, include_credits: true }),
  }));
}

async function reply(response: Response) {
  return (await response.json()) as Record<string, unknown>;
}

async function fund(amount: number) {
  await seedGrant({ userId: owner.userId, sourceId: crypto.randomUUID(), amount });
}

test("a rotated key settles only its admitted Cloud charge and stays invalid", async () => {
  await fund(100);
  const reference = (await admit()).headers.get("X-Credit-Settlement");
  assert.ok(reference);
  assert.equal((await admit({ "x-internal-secret": "wrong" })).headers.has("X-Credit-Settlement"), false);
  await ledger.rotateAccountKey({ ...owner, id, expectedKey: key });
  const charge = {
    admitted_key: key, settlement_ref: reference, amount: 25, idempotency_key: crypto.randomUUID(),
  };

  assert.equal((await post(charge)).status, 401);
  assert.equal((await post(charge, { "x-internal-secret": "wrong" })).status, 401);
  assert.equal((await post({ ...charge, admitted_key: "different" }, headers)).status, 403);
  assert.equal((await post({ license_key: key, amount: 25 }, headers)).status, 400);
  assert.equal((await reply(await admit())).valid, false);
  const result = await post(charge, headers);
  assert.equal(result.headers.get("X-Credit-Key-Rotated"), "true");
  assert.equal((await reply(result)).credits_remaining, 75);
  assert.equal((await post(charge, headers)).headers.get("Idempotency-Replayed"), "true");
  await db.update(accountKeys).set({ status: "revoked" }).where(eq(accountKeys.id, id));
  assert.equal((await post({ ...charge, idempotency_key: crypto.randomUUID() }, headers)).status, 400);
  assert.equal((await post(charge, headers)).headers.get("Idempotency-Replayed"), "true");
  assert.equal(await ledger.getCreditBalance(owner.userId), 75);
});

test("after revocation only a matching signed Cloud retry gets the original receipt", async (t) => {
  let now = Date.now();
  t.mock.method(Date, "now", () => now);
  await fund(100);
  const charge = {
    admitted_key: key,
    settlement_ref: (await admit()).headers.get("X-Credit-Settlement"),
    amount: 25,
    idempotency_key: crypto.randomUUID(),
  };
  const original = await reply(await post(charge, headers));
  assert.equal(original.credits_remaining, 75);
  await db.update(accountKeys).set({ status: "revoked" }).where(eq(accountKeys.id, id));

  const retry = await post(charge, headers);
  assert.equal(retry.status, 200);
  assert.equal(retry.headers.get("Idempotency-Replayed"), "true");
  assert.equal(retry.headers.get("X-Credit-Key-Rotated"), "true");
  assert.equal(retry.headers.has("X-Credit-Settlement"), false);
  assert.deepEqual(await reply(retry), original);

  assert.equal((await post(charge)).status, 401);
  assert.equal((await post({ ...charge, amount: 10 }, headers)).status, 400);
  assert.equal((await post({ ...charge, idempotency_key: crypto.randomUUID() }, headers)).status, 400);
  assert.equal((await post({ license_key: key, amount: 25, idempotency_key: charge.idempotency_key }, headers)).status, 400);
  now += 7 * 24 * 60 * 60 * 1000;
  assert.equal((await post(charge, headers)).status, 400);
  assert.equal((await reply(await admit())).valid, false);
  assert.equal(await ledger.getCreditBalance(owner.userId), 75);
});

test("a settlement reference cannot charge a different owner or an expired key", async () => {
  await fund(100);
  const reference = (await admit()).headers.get("X-Credit-Settlement");
  const charge = {
    admitted_key: key, settlement_ref: reference, amount: 25, idempotency_key: crypto.randomUUID(),
  };
  await seedUser("other");
  await seedGrant({ userId: "other", sourceId: crypto.randomUUID(), amount: 100 });
  await db.update(accountKeys).set({ userId: "other" }).where(eq(accountKeys.id, id));
  assert.equal((await post(charge, headers)).status, 403);
  await db.update(accountKeys).set({ userId: owner.userId, expiresAt: new Date(0) }).where(eq(accountKeys.id, id));
  assert.equal((await post(charge, headers)).status, 400);
  assert.equal(await ledger.getCreditBalance("other"), 100);
  assert.equal(await ledger.getCreditBalance(owner.userId), 100);
});

test("a legacy Cloud charge gets a reference for the next request, a public one is refused", async () => {
  await fund(100);
  const legacy = { license_key: key, amount: 25 };
  const first = await post(legacy, headers);
  const second = await post(legacy);
  assert.ok(first.headers.get("X-Credit-Settlement"));
  assert.equal(second.status, 401);
  assert.equal(second.headers.has("X-Credit-Settlement"), false);
  assert.equal(await ledger.getCreditBalance(owner.userId), 75);
});

test("a license key alone cannot create a receipt, even with no credits", async () => {
  const body = { license_key: key, amount: 25, idempotency_key: crypto.randomUUID() };
  assert.equal((await post(body)).status, 401);
  assert.equal((await post(body, { "x-internal-secret": "wrong" })).status, 401);
  await fund(100);
  assert.equal((await reply(await post(body, headers))).credits_remaining, 75);
});

test("a key expires at seven days even before the daily prune", async (t) => {
  let now = Date.now();
  t.mock.method(Date, "now", () => now);
  await fund(100);
  const body = { license_key: key, amount: 25, idempotency_key: crypto.randomUUID() };
  assert.equal((await reply(await post(body, headers))).credits_remaining, 75);
  now += 7 * 24 * 60 * 60 * 1000 - 1;
  assert.equal((await post(body, headers)).headers.get("Idempotency-Replayed"), "true");
  now += 1;
  const fresh = await post(body, headers);
  assert.equal(fresh.headers.has("Idempotency-Replayed"), false);
  assert.equal((await reply(fresh)).credits_remaining, 50);
  assert.equal((await post(body, headers)).headers.get("Idempotency-Replayed"), "true");
  assert.equal(await ledger.getCreditBalance(owner.userId), 50);
});

test("the daily prune removes only expired receipts", async (t) => {
  const { GET } = await import("../src/server/http/api/internal/sessions/prune/route");
  let now = Date.now();
  t.mock.method(Date, "now", () => now);
  const body = { license_key: key, amount: 25, idempotency_key: crypto.randomUUID() };
  assert.equal((await post(body, headers)).status, 200);
  now += 7 * 24 * 60 * 60 * 1000;
  const fresh = { ...body, idempotency_key: crypto.randomUUID() };
  assert.equal((await post(fresh, headers)).status, 200);
  const res = await GET(new Request("https://example.test/api/internal/sessions/prune", { headers }));
  assert.equal(res.status, 200);
  const receipts = await db.execute(sql`SELECT created_at FROM credit_deductions`);
  assert.deepEqual(receipts.rows, [{ created_at: now }]);
});

test("concurrent retries share a receipt, including after a later spend", async () => {
  await fund(100);
  const body = { license_key: key, amount: 25.25, idempotency_key: crypto.randomUUID() };
  const responses = await Promise.all([post(body, headers), post(body, headers)]);
  assert.equal(responses.filter((r) => r.headers.has("Idempotency-Replayed")).length, 1);
  const first = await reply(responses[0]);
  assert.equal(first.credits_remaining, 74.75);
  assert.deepEqual(await responses[1].json(), first);
  assert.equal((await post({ license_key: key, amount: 10 }, headers)).status, 200);
  assert.deepEqual(await (await post(body, headers)).json(), first);
  assert.equal((await post({ ...body, amount: 5 }, headers)).status, 409);
  await db.insert(accountKeys).values({ ...owner, key: "sibling" });
  assert.equal((await post({ ...body, license_key: "sibling" }, headers)).status, 409);
  assert.equal((await post({ ...body, idempotency_key: "" }, headers)).status, 400);
  assert.equal(await ledger.getCreditBalance(owner.userId), 64.75);
});

test("a failed batch rolls back the spend and its claim together", async () => {
  await fund(100);
  const body = { license_key: key, amount: 25, idempotency_key: crypto.randomUUID() };
  await db.execute(sql`CREATE TRIGGER fail_receipt BEFORE UPDATE ON credit_deductions
    BEGIN SELECT RAISE(ABORT, 'receipt refused'); END`);
  try {
    assert.equal((await post(body, headers)).status, 409);
    assert.equal(await ledger.getCreditBalance(owner.userId), 100);
  } finally {
    await db.execute(sql`DROP TRIGGER fail_receipt`);
  }
  assert.equal((await reply(await post(body, headers))).credits_remaining, 75);
});

test("a partial deduction reports five, then zero, and repeats the original five on replay", async () => {
  await fund(5);
  const body = { license_key: key, amount: 100 };
  const keyed = { ...body, idempotency_key: crypto.randomUUID() };
  const first = await reply(await post(keyed, headers));
  assert.equal(first.credits_deducted, 5);
  assert.equal(first.credits_remaining, 0);
  assert.equal((await reply(await post(body, headers))).credits_deducted, 0);
  await fund(5);
  assert.deepEqual(await (await post(keyed, headers)).json(), first);
  assert.equal((await reply(await post(body, headers))).credits_deducted, 5);
  assert.equal(await ledger.getCreditBalance(owner.userId), 0);
});
