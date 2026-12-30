/**
 * Fills `account_keys.key_hash` and `key_hint` from the readable `key` (#2012).
 *
 * A job of the site, not SQL in a migration: D1 has no hash function. It walks
 * every row, because a missing fingerprint is not the only fault it repairs. A
 * version of the site from before the columns (still serving while a deploy
 * lands, or back after a rollback) rotates `key` and leaves the old key's
 * fingerprint behind; `findAccountByKey` ignores such a one until this fixes it.
 *
 * Safe to run at any time and any number of times: a correct row is not
 * written, and a row whose key changed since the page was read does not match.
 */
import { asc, gt, sql } from "drizzle-orm";

import { runBatch } from "./d1/client";

import { db } from "@/src/db";
import { READ_ONLY, USE_D1, WRITES_PAUSED } from "@/src/db/backend";
import { rowsAffected } from "@/src/db/dialect";
import { accountKeys } from "@/src/db/schema";
import { accountKeyColumns } from "@/src/lib/account-key-fingerprint";

const PAGE_SIZE = 500;
/** Three parameters a row, and D1 allows 100 in a statement. */
const ROWS_PER_UPDATE = 30;

type KeyColumns = ReturnType<typeof accountKeyColumns>;

/** Returns how many rows it changed. */
async function update(rows: KeyColumns[]): Promise<number> {
  const values = sql.join(
    rows.map((row) => sql`(${row.key}, ${row.keyHash}, ${row.keyHint})`),
    sql`, `,
  );
  const statement = sql`WITH fresh (k, hash, hint) AS (VALUES ${values})
    UPDATE account_keys SET key_hash = fresh.hash, key_hint = fresh.hint
    FROM fresh WHERE account_keys."key" = fresh.k RETURNING account_keys.id`;

  if (USE_D1) return (await runBatch([statement]))[0].length;

  return rowsAffected(await db.execute(statement));
}

export async function fillAccountKeyFingerprints(): Promise<{
  checked: number;
  /** Rows that had no fingerprint. */
  missing: number;
  /** Rows that had another key's. */
  wrong: number;
  /** Rows written: `missing` + `wrong`, less any that changed meanwhile. */
  updated: number;
}> {
  // `db.execute` is not one of the calls the read-only modes refuse.
  if (READ_ONLY) throw new Error(WRITES_PAUSED);
  const totals = { checked: 0, missing: 0, wrong: 0, updated: 0 };
  let after: string | undefined;

  for (;;) {
    const page = await db
      .select({
        id: accountKeys.id,
        key: accountKeys.key,
        keyHash: accountKeys.keyHash,
        keyHint: accountKeys.keyHint,
      })
      .from(accountKeys)
      .where(after === undefined ? undefined : gt(accountKeys.id, after))
      .orderBy(asc(accountKeys.id))
      .limit(PAGE_SIZE);
    const stale: KeyColumns[] = [];

    for (const row of page) {
      const right = accountKeyColumns(row.key);

      if (row.keyHash === right.keyHash && row.keyHint === right.keyHint) {
        continue;
      }
      if (row.keyHash === null) totals.missing += 1;
      else totals.wrong += 1;
      stale.push(right);
    }
    for (let i = 0; i < stale.length; i += ROWS_PER_UPDATE) {
      totals.updated += await update(stale.slice(i, i + ROWS_PER_UPDATE));
    }
    totals.checked += page.length;
    if (page.length < PAGE_SIZE) return totals;
    after = page[page.length - 1].id;
  }
}
