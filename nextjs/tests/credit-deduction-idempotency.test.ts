/**
 * `idempotency_key` on `POST /api/license/credits` (#3086): a charge that is
 * sent twice is taken once. The REAL route and the REAL ledger run against a
 * real Postgres (PGlite, see `credit-ledger-harness.ts`) with the real
 * migrations, so the key table and its primary key are under test too.
 *
 * PGlite has one connection, so two transactions started together run one
 * after the other. The race this proves is the route's (both requests are in
 * flight at once), not two Postgres backends meeting on the same row.
 */
import assert from "node:assert/strict";
import { after, before, beforeEach, describe, test } from "node:test";

import { eq } from "drizzle-orm";
import { NextRequest } from "next/server";

import * as schema from "../src/db/schema";

import {
  cachedBalance,
  db,
  loadDbLayer,
  resetDatabase,
  seedGrant,
  seedUser,
} from "./credit-ledger-harness";
import { consoleSilencer } from "./module-mock";

const LICENSE = "HW-TEST-0000-3086";
const SIBLING = "HW-TEST-0001-3086";
const KEY = "req-3086:11111111-1111-4111-8111-111111111111";
const OTHER_KEY = "req-3086:22222222-2222-4222-8222-222222222222";

const logLines: string[] = [];
const logging = consoleSilencer(["error", "log", "warn"], logLines);

let POST: (req: NextRequest) => Promise<Response>;
let L: Awaited<ReturnType<typeof loadDbLayer>>;

before(async () => {
  logging.silence();
  L = await loadDbLayer();
  ({ POST } = await import("../app/api/license/credits/route"));
});

after(() => {
  logging.restore();
});

beforeEach(async () => {
  logLines.length = 0;
  await resetDatabase();
  await seedUser("u1");
  await seedGrant({ userId: "u1", sourceId: "g1", amount: 100 });
  await db.insert(schema.accountKeys).values([
    { userId: "u1", key: LICENSE, email: "u1@example.test" },
    { userId: "u1", key: SIBLING, email: "u1@example.test" },
  ]);
});

function charge(fields: Record<string, unknown> = {}): Promise<Response> {
  return POST(
    new NextRequest("https://hyperwhisper.test/api/license/credits", {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify({ license_key: LICENSE, amount: 10, ...fields }),
    }),
  );
}

const balance = () => L.getCreditBalance("u1");
const storedKeys = () => db.select().from(schema.creditDeductionKeys);

describe("POST /api/license/credits with an idempotency_key", () => {
  test("the same key twice deducts once and repeats the first reply", async () => {
    const first = await charge({ idempotency_key: KEY });
    const firstBody = await first.json();

    // Another charge lands in between, so "the original reply" and "the balance
    // now" are different numbers.
    await charge({ amount: 5, idempotency_key: OTHER_KEY });
    const second = await charge({ idempotency_key: KEY });

    assert.equal(first.status, 200);
    assert.equal(firstBody.credits_remaining, 90);
    assert.equal(firstBody.credits_deducted, 10);
    assert.equal(first.headers.get("idempotency-replayed"), null);
    assert.equal(second.status, 200);
    assert.deepEqual(await second.json(), firstBody);
    assert.equal(second.headers.get("idempotency-replayed"), "true");
    assert.equal(await balance(), 85);
    assert.equal(await cachedBalance("u1"), 85);
  });

  test("two concurrent requests with one key: one deduction, one reply", async () => {
    const replies = await Promise.all([
      charge({ idempotency_key: KEY }),
      charge({ idempotency_key: KEY }),
    ]);
    const bodies = await Promise.all(replies.map((r) => r.json()));

    assert.deepEqual(replies.map((r) => r.status), [200, 200]);
    assert.deepEqual(bodies[0], bodies[1]);
    assert.equal(bodies[0].credits_remaining, 90);
    assert.equal(
      replies.filter((r) => r.headers.get("idempotency-replayed") === "true").length,
      1,
    );
    assert.equal(await balance(), 90);
    assert.equal((await storedKeys()).length, 1);
  });

  test("two different keys are two charges", async () => {
    const [a, b] = await Promise.all([
      charge({ idempotency_key: KEY }),
      charge({ idempotency_key: OTHER_KEY }),
    ]);

    assert.deepEqual([a.status, b.status], [200, 200]);
    assert.equal(await balance(), 80);
    assert.equal((await storedKeys()).length, 2);
  });

  test("a key reused with another amount is refused with 409 and deducts nothing", async () => {
    await charge({ idempotency_key: KEY });
    const reused = await charge({ amount: 11, idempotency_key: KEY });

    assert.equal(reused.status, 409);
    assert.deepEqual(await reused.json(), {
      error: "idempotency_key was already used for a different charge",
    });
    assert.equal(await balance(), 90);
    // The original charge still replays.
    assert.equal((await charge({ idempotency_key: KEY })).status, 200);
    assert.equal(await balance(), 90);
  });

  test("a key reused with another license is refused with 409, even in one credit pool", async () => {
    await charge({ idempotency_key: KEY });
    const reused = await charge({ license_key: SIBLING, idempotency_key: KEY });

    assert.equal(reused.status, 409);
    assert.equal(await balance(), 90);
  });

  test("a repeated 2-decimal amount matches the stored one", async () => {
    for (let i = 0; i < 2; i++) {
      assert.equal((await charge({ amount: 0.29, idempotency_key: KEY })).status, 200);
    }
    assert.equal(await balance(), 99.71);
  });

  test("an overspend is written off once: the replay repeats 0 and logs no second shortfall", async () => {
    const shortfalls = () => logLines.filter((l) => l.includes("credits_shortfall")).length;

    const first = await charge({ amount: 250, idempotency_key: KEY });
    assert.equal((await first.json()).credits_remaining, 0);
    assert.equal(shortfalls(), 1);

    // Topped up since: a replay must not reach the new credits.
    await seedGrant({ userId: "u1", sourceId: "g2", amount: 40 });
    const second = await charge({ amount: 250, idempotency_key: KEY });
    assert.equal((await second.json()).credits_remaining, 0);
    assert.equal(shortfalls(), 1);
    assert.equal(await balance(), 40);
  });

  test("a charge that rolls back does not use up its key", async () => {
    const [{ id }] = await db
      .select({ id: schema.accountKeys.id })
      .from(schema.accountKeys)
      .where(eq(schema.accountKeys.key, LICENSE));

    // The spend fails after the key was claimed: no such user (FK).
    await assert.rejects(
      L.deductCreditBalanceOnce({
        idempotencyKey: KEY,
        accountKeyId: id,
        userId: "missing",
        amount: 10,
      }),
    );
    assert.equal((await storedKeys()).length, 0);

    const retried = await charge({ idempotency_key: KEY });
    assert.equal(retried.status, 200);
    assert.equal(retried.headers.get("idempotency-replayed"), null);
    assert.equal(await balance(), 90);
  });

  test("a revoked license is refused as before, on a repeat too", async () => {
    await charge({ idempotency_key: KEY });
    await db
      .update(schema.accountKeys)
      .set({ status: "revoked" })
      .where(eq(schema.accountKeys.key, LICENSE));

    for (const idempotency_key of [KEY, OTHER_KEY]) {
      const response = await charge({ idempotency_key });

      assert.equal(response.status, 400);
      assert.deepEqual(await response.json(), { error: "License is revoked" });
    }
    assert.equal(await balance(), 90);
    assert.equal((await storedKeys()).length, 1);
  });

  test("a malformed key is a 400 and deducts nothing", async () => {
    for (const bad of ["", "short", "x".repeat(101), "has a space in the key", "nul\u0000nul\u0000nul\u0000nul", 42, null]) {
      const response = await charge({ idempotency_key: bad });

      assert.equal(response.status, 400, String(bad));
      assert.match((await response.json()).error, /^idempotency_key must be /);
    }
    assert.equal(await balance(), 100);
    assert.equal((await storedKeys()).length, 0);
  });
});

describe("POST /api/license/credits without an idempotency_key", () => {
  test("every request is its own charge, and no key is stored", async () => {
    const first = await charge();
    const second = await charge();

    assert.deepEqual(await first.json(), { credits_remaining: 90, credits_deducted: 10 });
    assert.deepEqual(await second.json(), { credits_remaining: 80, credits_deducted: 10 });
    assert.equal(second.headers.get("idempotency-replayed"), null);
    assert.equal(await balance(), 80);
    assert.equal((await storedKeys()).length, 0);
  });
});
