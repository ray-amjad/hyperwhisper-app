/**
 * The credit ledger's writes on D1: the twins of the locked transactions in
 * `../credit-ledger.ts`, which documents the rules (oldest-first spend, refund
 * from the refunded grant only, floor at zero). Read `./client.ts` first.
 *
 * Amounts in this file are integer hundredths (`src/db/d1/hundredths.ts`).
 */
import type {
  CreditGrantInsert,
  CreditGrantRefund,
  CreditGrantRefundResult,
  StripeCreditGrantInsert,
} from "../credit-ledger";

import { createHash } from "node:crypto";

import { sql, type SQL } from "drizzle-orm";

import { runBatch, type Row } from "./client";

import { READ_ONLY } from "@/src/db/backend";
import { toHundredths } from "@/src/db/d1/hundredths";

const CREDIT_GRANT_TTL_MS = 365 * 24 * 60 * 60 * 1000;

export const CREDIT_RECEIPT_TTL_MS = 7 * 24 * 60 * 60 * 1000;

const credits = (row: Row | undefined, column: string): number =>
  Number(row?.[column] ?? 0) / 100;

function spendable(userId: string | SQL, now: number): SQL {
  return sql`user_id = ${userId}
    AND status = 'active'
    AND remaining_amount > 0
    AND (expires_at IS NULL OR expires_at > ${now})`;
}

/** The authoritative balance: what the active grants still hold. */
export function activeTotal(userId: string, now: number): SQL {
  return sql`SELECT coalesce(sum(remaining_amount), 0) AS total
    FROM credit_grants WHERE ${spendable(userId, now)}`;
}

/**
 * Set the cached balance of the user `owner` selects to the authoritative
 * total, in one statement. No row from `owner`, no write.
 */
function reconcile(owner: SQL, now: number): SQL {
  return sql`INSERT INTO credit_balances (id, user_id, balance, updated_at)
    SELECT ${crypto.randomUUID()}, owner.user_id,
      (SELECT coalesce(sum(remaining_amount), 0) FROM credit_grants
        WHERE ${spendable(sql`owner.user_id`, now)}),
      ${now}
    FROM (${owner}) AS owner WHERE true
    ON CONFLICT (user_id) DO UPDATE
      SET balance = excluded.balance, updated_at = excluded.updated_at
    RETURNING balance AS total`;
}

/**
 * Insert one grant for the user `owner` selects (a query returning one
 * `user_id`, or no row to refuse the grant), then add it to that user's cached
 * balance. The second statement looks for this call's own grant id, so a
 * duplicate source leaves the balance alone.
 */
export function grantStatements(
  owner: SQL,
  data: Omit<CreditGrantInsert, "userId">,
  now: number,
): [insert: SQL, increment: SQL] {
  const id = crypto.randomUUID();
  const amount = toHundredths(data.amount);

  return [
      sql`INSERT INTO credit_grants (id, user_id, source_type, source_id,
          original_amount, remaining_amount, refunded_amount, status,
          expires_at, created_at, updated_at, top_up_receipt_state)
        SELECT ${id}, owner.user_id, ${data.sourceType}, ${data.sourceId},
          ${amount}, ${amount}, 0, 'active',
          ${data.expiresAt?.getTime() ?? now + CREDIT_GRANT_TTL_MS}, ${now}, ${now},
          ${data.topUpReceipt ? "pending" : null}
        FROM (${owner}) AS owner WHERE true
        ON CONFLICT (source_type, source_id) DO NOTHING
        RETURNING id`,
      sql`INSERT INTO credit_balances (id, user_id, balance, updated_at)
        SELECT ${crypto.randomUUID()}, user_id, original_amount, ${now}
        FROM credit_grants WHERE id = ${id}
        ON CONFLICT (user_id) DO UPDATE
          SET balance = balance + excluded.balance,
              updated_at = excluded.updated_at
        RETURNING balance AS total`,
  ];
}

export async function grantCreditLot(
  data: CreditGrantInsert,
): Promise<{ status: "processed" | "duplicate"; balance: number }> {
  const now = Date.now();
  const statements = grantStatements(
    sql`SELECT ${data.userId} AS user_id`,
    data,
    now,
  );
  const [granted, balance, total] = await runBatch([
    ...statements,
    activeTotal(data.userId, now),
  ]);

  return granted.length > 0
    ? { status: "processed", balance: credits(balance[0], "total") }
    : { status: "duplicate", balance: credits(total[0], "total") };
}

export async function grantCreditsForStripeEvent(
  data: StripeCreditGrantInsert,
): Promise<"processed" | "duplicate"> {
  const now = Date.now();
  // The grant first, while "this object is not recorded yet" can still be asked.
  const statements = grantStatements(
    sql`SELECT ${data.userId} AS user_id WHERE NOT EXISTS (
      SELECT 1 FROM stripe_processed_events
      WHERE stripe_object_id = ${data.stripeObjectId})`,
    {
      amount: data.creditAmount,
      topUpReceipt: data.topUpReceipt,
      sourceType: data.sourceType ?? "stripe_credit_pack",
      sourceId: data.sourceId ?? data.stripeObjectId,
    },
    now,
  );
  const results = await runBatch([
    ...statements,
    sql`INSERT INTO stripe_processed_events
        (event_id, event_type, stripe_object_id, created_at)
      SELECT ${data.eventId}, ${data.eventType}, ${data.stripeObjectId}, ${now}
      WHERE NOT EXISTS (SELECT 1 FROM stripe_processed_events
        WHERE stripe_object_id = ${data.stripeObjectId})
      RETURNING event_id`,
  ]);

  return results[2].length > 0 ? "processed" : "duplicate";
}

export async function refundCreditGrant(
  data: CreditGrantRefund,
): Promise<CreditGrantRefundResult> {
  const now = Date.now();
  // The running total this refund brings the grant to, capped at the grant.
  const target =
    data.refundedCreditsTotal === undefined
      ? sql`original_amount`
      : sql`min(original_amount, max(0, ${toHundredths(data.refundedCreditsTotal)}))`;
  const thisGrant = sql`source_type = ${data.sourceType} AND source_id = ${data.sourceId}`;
  const [before] = await runBatch([
    sql`SELECT ${target} - refunded_amount AS refund_now,
        min(remaining_amount, ${target} - refunded_amount) AS removed
      FROM credit_grants WHERE ${thisGrant}`,
    sql`UPDATE credit_grants SET
        status = CASE WHEN remaining_amount <= ${target} - refunded_amount
          THEN 'refunded' ELSE status END,
        remaining_amount = max(0, remaining_amount - (${target} - refunded_amount)),
        refunded_amount = ${target},
        updated_at = ${now}
      WHERE ${thisGrant} AND ${target} > refunded_amount`,
    reconcile(sql`SELECT user_id FROM credit_grants WHERE ${thisGrant}`, now),
  ]);

  if (before.length === 0) {
    return { status: "not_found", refundedAmount: 0, removedAmount: 0 };
  }
  const refundedAmount = credits(before[0], "refund_now");

  if (refundedAmount <= 0) {
    return { status: "duplicate", refundedAmount: 0, removedAmount: 0 };
  }

  return {
    status: "processed",
    refundedAmount,
    removedAmount: credits(before[0], "removed"),
  };
}

/**
 * Oldest-first spend in one UPDATE. `before` is what the grants ahead of this
 * one hold, so each grant gives `amount - before`, up to all it has. Postgres
 * sorts NULL expiries last by default; SQLite has to be told.
 */
function spend(userId: string, wanted: number, now: number, guard: SQL): SQL {
  return sql`WITH queue AS (
        SELECT id AS grant_id,
          coalesce(sum(remaining_amount) OVER (
            ORDER BY expires_at ASC NULLS LAST, created_at ASC, id
            ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING), 0) AS before
        FROM credit_grants WHERE ${spendable(userId, now)})
      UPDATE credit_grants SET
        status = CASE WHEN remaining_amount <= ${wanted} - queue.before
          THEN 'spent' ELSE 'active' END,
        remaining_amount = max(0, remaining_amount - (${wanted} - queue.before)),
        updated_at = ${now}
      FROM queue
      WHERE credit_grants.id = queue.grant_id AND queue.before < ${wanted}
        AND ${guard}`;
}

export async function spendCreditGrantsByProvenance(
  userId: string,
  amount: number,
): Promise<{ balance: number; deductedAmount: number }> {
  const now = Date.now();
  const wanted = Math.max(0, toHundredths(amount));
  const [available, , balance] = await runBatch([
    activeTotal(userId, now),
    spend(userId, wanted, now, sql`true`),
    reconcile(sql`SELECT ${userId} AS user_id`, now),
  ]);

  return {
    balance: credits(balance[0], "total"),
    deductedAmount: Math.min(credits(available[0], "total"), wanted / 100),
  };
}

function receiptHash(idempotencyKey: string): string {
  return createHash("sha256").update(idempotencyKey).digest("hex");
}

/** Read only: a key that has lost access must never claim a new charge. */
export async function findCreditReceipt(
  accountKeyId: string,
  amount: number,
  idempotencyKey: string,
) {
  const [[receipt]] = await runBatch([
    sql`SELECT deducted, remaining FROM credit_deductions
      WHERE key_hash = ${receiptHash(idempotencyKey)} AND account_key_id = ${accountKeyId}
        AND amount = ${toHundredths(amount)} AND remaining IS NOT NULL
        AND created_at > ${Date.now() - CREDIT_RECEIPT_TTL_MS}`,
  ]);

  if (!receipt) return null;

  return {
    status: "replayed" as const,
    balance: credits(receipt, "remaining"),
    deductedAmount: credits(receipt, "deducted"),
  };
}

/**
 * A NULL remaining balance marks a claim inside this batch only. D1 serializes
 * batches, so a duplicate sees a finished receipt and skips BOTH writes. A
 * failed batch rolls back the claim along with any changed grants.
 */
export async function deductOnce(
  userId: string,
  amount: number,
  accountKeyId: string,
  idempotencyKey: string,
): Promise<
  | { status: "conflict" }
  | { status: "applied" | "replayed"; balance: number; deductedAmount: number }
> {
  const now = Date.now();
  const wanted = toHundredths(amount);
  const hash = receiptHash(idempotencyKey);
  const pending = sql`key_hash = ${hash} AND remaining IS NULL`;
  const claimed = sql`EXISTS (SELECT 1 FROM credit_deductions WHERE ${pending})`;
  // Cloud retries within seconds, so a key reused after seven days is a new
  // charge. Expire this key atomically even if the daily prune hasn't run yet.
  const [, inserted, , , , receipts] = await runBatch([
    sql`DELETE FROM credit_deductions
      WHERE key_hash = ${hash} AND created_at <= ${now - CREDIT_RECEIPT_TTL_MS}`,
    sql`INSERT INTO credit_deductions
        (key_hash, account_key_id, amount, deducted, created_at)
      SELECT ${hash}, id, ${wanted}, min(${wanted}, (${activeTotal(userId, now)})), ${now}
      FROM account_keys WHERE id = ${accountKeyId} AND user_id = ${userId}
        AND status = 'granted' AND (expires_at IS NULL OR expires_at > ${now})
      ON CONFLICT (key_hash) DO NOTHING RETURNING key_hash`,
    spend(userId, wanted, now, claimed),
    reconcile(sql`SELECT ${userId} AS user_id WHERE ${claimed}`, now),
    sql`UPDATE credit_deductions SET remaining =
        (SELECT balance FROM credit_balances WHERE user_id = ${userId})
      WHERE ${pending}`,
    sql`SELECT account_key_id, amount, deducted, remaining
      FROM credit_deductions WHERE key_hash = ${hash}`,
  ]);
  const receipt = receipts[0];

  if (!receipt || receipt.remaining == null) {
    throw new Error("Missing credit receipt");
  }
  if (receipt.account_key_id !== accountKeyId || receipt.amount !== wanted) {
    return { status: "conflict" };
  }

  return {
    status: inserted.length ? "applied" : "replayed",
    balance: credits(receipt, "remaining"),
    deductedAmount: credits(receipt, "deducted"),
  };
}

export async function getCreditBalance(userId: string): Promise<number> {
  const now = Date.now();
  const [cached, total] = await runBatch([
    sql`SELECT balance AS total FROM credit_balances WHERE user_id = ${userId}`,
    activeTotal(userId, now),
  ]);

  // Heal the cache when it drifted, as the Postgres path does.
  if (cached[0]?.total !== total[0]?.total && !READ_ONLY) {
    await runBatch([reconcile(sql`SELECT ${userId} AS user_id`, now)]);
  }

  return credits(total[0], "total");
}

export async function getCreditBalancesForUsers(
  userIds: string[],
): Promise<Map<string, number>> {
  const map = new Map(userIds.map((id) => [id, 0]));

  if (userIds.length === 0) return map;
  const [rows] = await runBatch([
    sql`SELECT user_id, sum(remaining_amount) AS total FROM credit_grants
      WHERE user_id IN (SELECT value FROM json_each(${JSON.stringify(userIds)}))
        AND status = 'active' AND remaining_amount > 0
        AND (expires_at IS NULL OR expires_at > ${Date.now()})
      GROUP BY user_id`,
  ]);

  for (const row of rows) map.set(String(row.user_id), credits(row, "total"));

  return map;
}
