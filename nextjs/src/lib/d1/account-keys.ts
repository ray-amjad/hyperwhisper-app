/**
 * Account Key writes on D1: the twins of the locked transactions in
 * `../db-layer.ts`, which documents who may do what and why. Read
 * `./client.ts` first.
 *
 * Each function runs its batch, and only when the batch changed nothing reads
 * the row to say why. A refusal is therefore never a stale decision, only (at
 * worst) a reason that was true a moment later.
 */
import { and, desc, eq, sql, type SQL } from "drizzle-orm";

import type {
  AccountKeyRow,
  DeleteAccountKeyResult,
  GrantToGrantedKeyResult,
  IssueAccountKeyResult,
  RotateAccountKeyResult,
} from "../db-layer";
import type { CreditGrantInsert } from "../credit-ledger";

import { runBatch } from "./client";
import { activeTotal, grantStatements } from "./ledger";

import {
  ACCOUNT_KEY_DELETED_STATUS,
  MAX_ACCOUNT_KEYS_ISSUED_PER_DAY,
  MAX_LIVE_ACCOUNT_KEYS,
} from "@/lib/account-key-limits";
import { db } from "@/src/db";
import {
  accountKeyColumns,
  showsAccountKey,
} from "@/src/lib/account-key-fingerprint";
import { accountKeys } from "@/src/db/schema";

const DAY_MS = 24 * 60 * 60 * 1000;

async function findKey(where: SQL): Promise<AccountKeyRow | null> {
  const [row] = await db.select().from(accountKeys).where(where).limit(1);

  return row ?? null;
}

/** The key row an insert or update of ours must have left behind. */
async function readKey(id: string): Promise<AccountKeyRow> {
  const row = await findKey(eq(accountKeys.id, id));

  if (!row) throw new Error("Account Key row is missing after a write");

  return row;
}

/** Delete the user's web sessions, except one, while `when` still holds. */
function sweepSessions(
  userId: string,
  keepSessionId: string | undefined,
  when: SQL,
): SQL {
  return sql`DELETE FROM session WHERE user_id = ${userId}
    AND id <> ${keepSessionId ?? ""} AND ${when}`;
}

function clearDevices(keyId: string, when: SQL): SQL {
  return sql`DELETE FROM device_validations
    WHERE license_key_id = ${keyId} AND ${when} RETURNING id`;
}

interface OwnedKey {
  id: string;
  userId: string;
  email: string;
  /** The key as the page showed it. */
  expectedKey: string;
  keepSessionId?: string;
}

/**
 * The caller's own live key, still holding `key`: the string its row held when
 * this call looked it up from what the page showed. A rotation in between
 * changes the string, and the write finds nothing.
 */
function ownedLiveKey(input: OwnedKey, key: string): SQL {
  return sql`id = ${input.id} AND user_id = ${input.userId}
    AND email = ${input.email} AND status = 'granted' AND expires_at IS NULL
    AND "key" = ${key}`;
}

type Refusal = { status: "not_found" | "not_granted" | "stale" };

/** Why the caller may not change this key as `row` stands. Null: they may. */
function refusal(input: OwnedKey, row: AccountKeyRow | null): Refusal | null {
  if (!row || row.userId !== input.userId || row.email !== input.email) {
    return { status: "not_found" };
  }
  if (row.status !== "granted" || row.expiresAt) return { status: "not_granted" };
  if (!showsAccountKey(input.expectedKey, row.key)) return { status: "stale" };

  return null;
}

/** `input.email` is already normalised. `newKey` is unused when picked. */
export async function rotateAccountKey(
  input: OwnedKey,
  newKey: string,
): Promise<RotateAccountKeyResult> {
  const row = await findKey(eq(accountKeys.id, input.id));
  const refused = refusal(input, row);

  if (!row || refused) return refused ?? { status: "not_found" };
  const next = accountKeyColumns(newKey);
  // True only after this call's UPDATE: nobody else holds `newKey`.
  const rotated = sql`EXISTS (SELECT 1 FROM account_keys
    WHERE id = ${input.id} AND "key" = ${newKey})`;
  const [updated, devices] = await runBatch([
    sql`UPDATE account_keys SET "key" = ${newKey},
        key_hash = ${next.keyHash}, key_hint = ${next.keyHint}
      WHERE ${ownedLiveKey(input, row.key)} RETURNING id`,
    clearDevices(input.id, rotated),
    sweepSessions(input.userId, input.keepSessionId, rotated),
  ]);

  if (updated.length === 0) {
    const now = await findKey(eq(accountKeys.id, input.id));

    return refusal(input, now) ?? { status: "stale" };
  }

  return {
    status: "rotated",
    license: { ...(await readKey(input.id)), key: newKey },
    previousKey: row.key,
    devicesCleared: devices.length,
  };
}

/** One INSERT holds the caps: it counts and writes in the same statement. */
export async function issueAccountKey(
  input: { userId: string; email: string },
  newKey: string,
): Promise<IssueAccountKeyResult> {
  const id = crypto.randomUUID();
  const now = Date.now();
  const next = accountKeyColumns(newKey);
  const live = sql`user_id = ${input.userId} AND email = ${input.email}
    AND status = 'granted' AND expires_at IS NULL`;
  const liveCount = sql`(SELECT count(*) FROM account_keys WHERE ${live})`;
  const recentCount = sql`(SELECT count(*) FROM account_keys
    WHERE user_id = ${input.userId} AND created_at >= ${now - DAY_MS})`;
  const [counts, inserted] = await runBatch([
    sql`SELECT ${liveCount} AS live, ${recentCount} AS recent`,
    sql`INSERT INTO account_keys
        (id, user_id, "key", key_hash, key_hint, email, status,
          stripe_customer_id, created_at)
      SELECT ${id}, ${input.userId}, ${newKey}, ${next.keyHash},
        ${next.keyHint}, ${input.email}, 'granted',
        (SELECT stripe_customer_id FROM account_keys
          WHERE ${live} AND stripe_customer_id IS NOT NULL
          ORDER BY created_at DESC, id LIMIT 1),
        ${now}
      WHERE ${liveCount} BETWEEN 1 AND ${MAX_LIVE_ACCOUNT_KEYS - 1}
        AND ${recentCount} < ${MAX_ACCOUNT_KEYS_ISSUED_PER_DAY}
      RETURNING id`,
  ]);

  if (inserted.length > 0) {
    return { status: "issued", license: await readKey(id) };
  }
  const liveKeys = Number(counts[0]?.live ?? 0);

  if (liveKeys === 0) return { status: "no_live_key" };
  if (liveKeys >= MAX_LIVE_ACCOUNT_KEYS) return { status: "cap_reached" };

  return { status: "daily_limit" };
}

/**
 * The status change comes LAST: the two sweeps ask the same question it does,
 * and it is what makes the answer no.
 */
export async function deleteAccountKey(
  input: OwnedKey,
): Promise<DeleteAccountKeyResult> {
  const row = await findKey(eq(accountKeys.id, input.id));
  const refused = refusal(input, row);

  if (!row || refused) return refused ?? { status: "not_found" };
  const deletable = sql`EXISTS (SELECT 1 FROM account_keys
      WHERE ${ownedLiveKey(input, row.key)})
    AND EXISTS (SELECT 1 FROM account_keys
      WHERE user_id = ${input.userId} AND email = ${input.email}
        AND status = 'granted' AND id <> ${input.id})`;
  const [devices, , updated] = await runBatch([
    clearDevices(input.id, deletable),
    sweepSessions(input.userId, input.keepSessionId, deletable),
    sql`UPDATE account_keys SET status = ${ACCOUNT_KEY_DELETED_STATUS}
      WHERE id = ${input.id} AND ${deletable} RETURNING id`,
  ]);

  if (updated.length === 0) {
    const now = await findKey(eq(accountKeys.id, input.id));

    return refusal(input, now) ?? { status: "last_key" };
  }

  return {
    status: "deleted",
    license: { ...(await readKey(input.id)), status: "granted" },
    devicesCleared: devices.length,
  };
}

export async function revokeAccountKey(
  id: string,
  userId: string,
  options: { actingUserId?: string },
): Promise<{ revoked: boolean }> {
  const revocable = sql`EXISTS (SELECT 1 FROM account_keys
    WHERE id = ${id} AND status <> ${ACCOUNT_KEY_DELETED_STATUS})`;
  const results = await runBatch([
    ...(options.actingUserId === userId
      ? []
      : [sweepSessions(userId, undefined, revocable)]),
    sql`UPDATE account_keys SET status = 'revoked'
      WHERE id = ${id} AND status <> ${ACCOUNT_KEY_DELETED_STATUS}
      RETURNING id`,
  ]);

  return { revoked: results[results.length - 1].length > 0 };
}

/**
 * Mint the internal bundle for `email` unless it already holds a granted key.
 * Every statement hangs off "no granted key yet" or off an id made here, so of
 * several calls at once exactly one mints and the others return its key.
 */
export async function provisionAccountKey(
  email: string,
  newKey: string,
  credits: number,
): Promise<AccountKeyRow> {
  const now = Date.now();
  const userId = crypto.randomUUID();
  const keyId = crypto.randomUUID();
  const next = accountKeyColumns(newKey);
  const noKeyYet = sql`NOT EXISTS (SELECT 1 FROM account_keys
    WHERE email = ${email} AND status = 'granted')`;

  await runBatch([
    // Same rows as `getOrCreateUser`: the address is not proven yet.
    sql`INSERT INTO user
        (id, name, email, email_verified, created_at, updated_at, role)
      SELECT ${userId}, ${email.split("@")[0]}, ${email}, 0, ${now}, ${now}, 'user'
      WHERE ${noKeyYet}
      ON CONFLICT (email) DO NOTHING`,
    sql`INSERT INTO account
        (id, account_id, provider_id, user_id, created_at, updated_at)
      SELECT ${`magic-link-${userId}`}, id, 'magic-link', id, ${now}, ${now}
      FROM user WHERE id = ${userId}`,
    sql`INSERT INTO account_keys
        (id, user_id, "key", key_hash, key_hint, email, status, created_at)
      SELECT ${keyId}, id, ${newKey}, ${next.keyHash}, ${next.keyHint},
        ${email}, 'granted', ${now}
      FROM user WHERE email = ${email} AND ${noKeyYet}`,
    ...grantStatements(
      sql`SELECT user_id FROM account_keys WHERE id = ${keyId}`,
      { amount: credits, sourceType: "internal_bundle", sourceId: keyId },
      now,
    ),
  ]);

  const [granted] = await db
    .select()
    .from(accountKeys)
    .where(and(eq(accountKeys.email, email), eq(accountKeys.status, "granted")))
    .orderBy(desc(accountKeys.createdAt))
    .limit(1);

  if (!granted) throw new Error("Failed to insert license key");

  return granted;
}

export async function grantCreditLotToGrantedKey(
  id: string,
  grant: Omit<CreditGrantInsert, "userId">,
): Promise<GrantToGrantedKeyResult> {
  const now = Date.now();
  const thisKey = sql`id = ${id}`;
  // The key's row as the batch saw it, so the reason matches what happened.
  const [seen, granted, balance] = await runBatch([
    sql`SELECT id, status, expires_at FROM account_keys WHERE ${thisKey}`,
    ...grantStatements(
      sql`SELECT user_id FROM account_keys
        WHERE ${thisKey} AND status = 'granted' AND expires_at IS NULL`,
      grant,
      now,
    ),
  ]);

  if (seen.length === 0) return { status: "license_not_found" };
  const license = {
    ...(await readKey(String(seen[0].id))),
    status: String(seen[0].status),
  };

  if (license.status !== "granted" || seen[0].expires_at !== null) {
    return { status: "license_not_granted", license };
  }
  if (granted.length > 0) {
    return {
      status: "processed",
      balance: Number(balance[0]?.total ?? 0) / 100,
      license,
    };
  }
  const [total] = await runBatch([activeTotal(license.userId, now)]);

  return {
    status: "duplicate",
    balance: Number(total[0]?.total ?? 0) / 100,
    license,
  };
}

/** Move the account to `email` (normalised); see `updateCustomerEmail`. */
export async function updateCustomerEmail(
  userId: string,
  email: string,
  options: { actingUserId?: string },
): Promise<void> {
  await runBatch([
    sql`UPDATE user SET email = ${email}, email_verified = 0,
      updated_at = ${Date.now()} WHERE id = ${userId}`,
    sql`UPDATE account_keys SET email = ${email}, stripe_customer_id = NULL
      WHERE user_id = ${userId}`,
    ...(options.actingUserId === userId
      ? []
      : [sweepSessions(userId, undefined, sql`true`)]),
  ]);
}
