/** `d1-readonly`: balances still answer, and no write gets through. */
import "./d1-readonly-only";

import assert from "node:assert/strict";
import { before, test } from "node:test";

import { sql } from "drizzle-orm";

import { db, loadDbLayer, migrateOnce } from "./credit-ledger-harness";

let L: Awaited<ReturnType<typeof loadDbLayer>>;

before(async () => {
  await migrateOnce();
  L = await loadDbLayer();
  await db.execute(
    sql`INSERT INTO user (id, name, email) VALUES ('u1', 'u1', 'u1@example.test')`,
  );
  await db.execute(sql`INSERT INTO credit_grants
    (id, user_id, source_type, source_id, original_amount, remaining_amount)
    VALUES ('g1', 'u1', 'admin_manual', 's1', 500, 500)`);
});

test("a balance is read without healing the cache, and a spend is refused", async () => {
  assert.equal(await L.getCreditBalance("u1"), 5);
  await assert.rejects(L.spendCreditGrantsByProvenance("u1", 1), {
    message: "Database writes are paused",
  });
  await assert.rejects(L.revokeAccountKey("k", "u1"), {
    message: "Database writes are paused",
  });
  const { rows } = await db.execute(sql`SELECT 1 FROM credit_balances`);

  assert.equal(rows.length, 0);
});
