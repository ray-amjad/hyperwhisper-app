/**
 * Temporary test keys: a working Account Key that an agent makes for one test
 * of the real product, and that stops by itself.
 *
 * Each key is alone on its own account, at an address that cannot receive mail
 * (`.invalid`, RFC 2606), so it is never a customer's. `account_keys.expires_at`
 * is its mark and its end: null on every customer key. After it the key reads as
 * `expired` (`db-layer.ts`), the credits stop counting (`credit_grants.expires_at`),
 * and the licence API has told HyperWhisper Cloud the same moment, so its cache
 * ends then too. Such a key cannot be replaced, multiplied or topped up.
 */
import { and, count, gte, isNotNull, sql } from "drizzle-orm";

import { accountKeyColumns } from "./account-key-fingerprint";
import { grantCreditLotInTransaction } from "./credit-ledger";
import { runBatch } from "./d1/client";
import { grantStatements } from "./d1/ledger";
import {
  findAccountById,
  generateUnusedAccountKey,
  getOrCreateUser,
  revokeAccountKey,
} from "./db-layer";

import { db } from "@/src/db";
import { USE_D1 } from "@/src/db/backend";
import { accountKeys } from "@/src/db/schema";

const HOUR_MS = 60 * 60 * 1000;
const DAY_MS = 24 * HOUR_MS;

export const TEMPORARY_KEY_LIFETIME_MS = HOUR_MS;
/** $0.50 at 1,000 credits per dollar. */
export const TEMPORARY_KEY_CREDITS = 500;
/** In any 24 hours, switched off ones included. */
export const TEMPORARY_KEYS_PER_DAY = 10;
export const TEMPORARY_KEY_EMAIL_DOMAIN = "test.hyperwhisper.invalid";

/** Any constant works; it only keeps this advisory lock apart from the others. */
const TEMPORARY_KEY_LOCK = 3336;

export interface TemporaryKey {
  id: string;
  key: string;
  email: string;
  expiresAt: Date;
}

/** `label` is shown as the account's name. Null: the day's keys are used up. */
export async function createTemporaryKey(
  label: string,
): Promise<TemporaryKey | null> {
  const id = crypto.randomUUID();
  const now = Date.now();
  const made: TemporaryKey = {
    id,
    key: await generateUnusedAccountKey(),
    email: `temporary-${id}@${TEMPORARY_KEY_EMAIL_DOMAIN}`,
    expiresAt: new Date(now + TEMPORARY_KEY_LIFETIME_MS),
  };
  const grant = {
    amount: TEMPORARY_KEY_CREDITS,
    sourceType: "temporary_key",
    sourceId: id,
    expiresAt: made.expiresAt,
  } as const;

  return (await (USE_D1 ? createOnD1 : createOnPostgres)(made, label, grant, now))
    ? made
    : null;
}

type Grant = Parameters<typeof grantStatements>[1];

/** The INSERT of the user holds the daily limit; the rest hangs off its row. */
async function createOnD1(
  made: TemporaryKey,
  label: string,
  grant: Grant,
  now: number,
): Promise<boolean> {
  const userId = crypto.randomUUID();
  const columns = accountKeyColumns(made.key);
  const [created] = await runBatch([
    sql`INSERT INTO user
        (id, name, email, email_verified, created_at, updated_at, role)
      SELECT ${userId}, ${label}, ${made.email}, 0, ${now}, ${now}, 'user'
      WHERE (SELECT count(*) FROM account_keys
        WHERE expires_at IS NOT NULL AND created_at >= ${now - DAY_MS})
        < ${TEMPORARY_KEYS_PER_DAY}
      RETURNING id`,
    sql`INSERT INTO account_keys
        (id, user_id, "key", key_hash, key_hint, email, status, created_at,
          expires_at)
      SELECT ${made.id}, id, ${columns.key}, ${columns.keyHash},
        ${columns.keyHint}, email, 'granted', ${now},
        ${made.expiresAt.getTime()}
      FROM user WHERE id = ${userId}`,
    ...grantStatements(
      sql`SELECT id AS user_id FROM user WHERE id = ${userId}`,
      grant,
      now,
    ),
  ]);

  return created.length > 0;
}

async function createOnPostgres(
  made: TemporaryKey,
  label: string,
  grant: Grant,
  now: number,
): Promise<boolean> {
  return db.transaction(async (tx) => {
    // Held to the end, so two calls at once cannot both take the last place.
    await tx.execute(sql`SELECT pg_advisory_xact_lock(${TEMPORARY_KEY_LOCK})`);
    const [recent] = await tx
      .select({ n: count() })
      .from(accountKeys)
      .where(
        and(
          isNotNull(accountKeys.expiresAt),
          gte(accountKeys.createdAt, new Date(now - DAY_MS)),
        ),
      );

    if (recent.n >= TEMPORARY_KEYS_PER_DAY) return false;

    const owner = await getOrCreateUser(made.email, { name: label }, tx);

    if (!owner) throw new Error("Failed to create the test account");
    await tx.insert(accountKeys).values({
      ...made,
      ...accountKeyColumns(made.key),
      userId: owner.id,
    });
    await grantCreditLotInTransaction(tx, { ...grant, userId: owner.id });

    return true;
  });
}

/**
 * Switch a temporary key off before its end. Null when `id` is not one: a
 * customer's key is never touched. A second call answers the same.
 */
export async function revokeTemporaryKey(
  id: string,
): Promise<{ key: string } | null> {
  const row = await findAccountById(id);

  if (!row?.expiresAt) return null;
  await revokeAccountKey(row.id, row.userId);

  return { key: row.key };
}
