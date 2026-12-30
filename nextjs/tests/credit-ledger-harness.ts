/**
 * Test harness for the credit ledger in `src/lib/credit-ledger.ts`: granting a
 * credit lot, the Stripe event dedup, spending oldest-first, the refund
 * clawback, and the balance reads that heal the `credit_balances` cache.
 *
 * That code is raw SQL with `FOR UPDATE`, `ON CONFLICT` and `now()`. A fake
 * query builder would only check that the SQL was written, not that it is
 * right. So the harness gives `src/db/index.ts` a real Postgres instead:
 * PGlite, an in-process WebAssembly build of Postgres. It needs no server,
 * so it runs in tools/check.sh as it does here. The schema comes from the real
 * migrations in `nextjs/drizzle`, applied by the real Drizzle migrator.
 * With DATABASE_MODE=d1 it gives a real D1 instead (`d1-database.ts`).
 *
 * The mock is installed when this module is evaluated, and `loadDbLayer()`
 * is the only way the tests reach the ledger (through the re-exports in
 * `src/lib/db-layer.ts`). A test file that imports `src/lib/credit-ledger.ts`
 * or `src/lib/db-layer.ts` itself would bind to the real `pg` pool, so do not.
 */
import { PGlite } from "@electric-sql/pglite";
import { sql } from "drizzle-orm";
import { drizzle } from "drizzle-orm/pglite";
import { migrate } from "drizzle-orm/pglite/migrator";

import * as schema from "../src/db/schema";
import { USE_D1 } from "../src/db/backend";

import { createD1 } from "./d1-database";
import { moduleMock, moduleUrl } from "./module-mock";

function createPostgres() {
  const pg = drizzle(new PGlite(), { schema });

  return {
    db: pg,
    migrate: () =>
      migrate(pg, {
        migrationsFolder: new URL("../drizzle", import.meta.url).pathname,
      }),
  };
}

type Database = ReturnType<typeof createPostgres>;

/** `npm run test:d1` sets DATABASE_MODE=d1: the same tests, on a real D1. */
const database = USE_D1
  ? (createD1() as unknown as Database)
  : createPostgres();

export const db = database.db;

moduleMock.module(moduleUrl("../src/db/index.ts"), {
  namedExports: { db },
});

let migrated: Promise<void> | null = null;

/** Apply every migration of the chosen database once per test file. */
export function migrateOnce(): Promise<void> {
  migrated ??= database.migrate();
  return migrated;
}

/** Empty every table the ledger touches. The users go last (FK cascade). */
export async function resetDatabase(): Promise<void> {
  await migrateOnce();
  await db.execute(sql`
    TRUNCATE credit_grants, credit_balances, stripe_processed_events,
      account_keys, account, session, sign_in_email_limits,
      stripe_payment_reviews, "user" CASCADE
  `);
}

/** Insert a bare user row and return its id. The ledger rows need one (FK). */
export async function seedUser(id: string): Promise<string> {
  await db.insert(schema.user).values({
    id,
    name: id,
    email: `${id}@example.test`,
    emailVerified: false,
  });
  return id;
}

export interface GrantRow {
  id: string;
  userId: string;
  sourceType: string;
  sourceId: string;
  original: number;
  remaining: number;
  refunded: number;
  status: string;
  expiresAt: Date | null;
}

/** Insert a grant row directly, for states the public API cannot make. */
export async function seedGrant(g: {
  userId: string;
  sourceType?: string;
  sourceId: string;
  amount: number;
  remaining?: number;
  status?: string;
  expiresAt?: Date | null;
  createdAt?: Date;
}): Promise<string> {
  const [row] = await db
    .insert(schema.creditGrants)
    .values({
      userId: g.userId,
      sourceType: g.sourceType ?? "admin_manual",
      sourceId: g.sourceId,
      originalAmount: g.amount.toString(),
      remainingAmount: (g.remaining ?? g.amount).toString(),
      status: g.status ?? "active",
      expiresAt: g.expiresAt === undefined ? null : g.expiresAt,
      ...(g.createdAt ? { createdAt: g.createdAt } : {}),
    })
    .returning({ id: schema.creditGrants.id });
  return row.id;
}

/** Every grant of a user, keyed by source id, as plain numbers. */
export async function grantsBySource(userId: string): Promise<Map<string, GrantRow>> {
  const rows = await db.query.creditGrants.findMany({
    where: (t, { eq }) => eq(t.userId, userId),
  });
  return new Map(
    rows.map((r) => [
      r.sourceId,
      {
        id: r.id,
        userId: r.userId,
        sourceType: r.sourceType,
        sourceId: r.sourceId,
        original: Number(r.originalAmount),
        remaining: Number(r.remainingAmount),
        refunded: Number(r.refundedAmount),
        status: r.status,
        expiresAt: r.expiresAt,
      },
    ]),
  );
}

/** The cached balance row, or null when the cache has no row. */
export async function cachedBalance(userId: string): Promise<number | null> {
  const row = await db.query.creditBalances.findFirst({
    where: (t, { eq }) => eq(t.userId, userId),
  });
  return row ? Number(row.balance) : null;
}

/** Write the cache directly, to model drift between it and the grants. */
export async function setCachedBalance(userId: string, balance: number): Promise<void> {
  await db
    .insert(schema.creditBalances)
    .values({ userId, balance: balance.toString() })
    .onConflictDoUpdate({
      target: schema.creditBalances.userId,
      set: { balance: balance.toString() },
    });
}

export async function stripeEventCount(): Promise<number> {
  const r = await db.execute<{ n: number }>(
    sql`SELECT count(*)::int AS n FROM stripe_processed_events`,
  );
  return Number(r.rows[0].n);
}

export async function loadDbLayer() {
  await migrateOnce();
  return import("../src/lib/db-layer");
}

/** Insert many rows in pieces: D1 allows 100 bound parameters a statement. */
export async function insertInPieces<Row>(
  rows: Row[],
  insert: (piece: Row[]) => Promise<unknown>,
): Promise<void> {
  for (let i = 0; i < rows.length; i += 9) await insert(rows.slice(i, i + 9));
}

/** Run `hook` once, right after the next atomic write has finished. */
export function afterNextAtomicWrite(hook: () => Promise<void>): {
  restore(): void;
} {
  const target = (
    USE_D1 ? (db as unknown as { $client: object }).$client : db
  ) as Record<string, (...args: unknown[]) => Promise<unknown>>;
  const method = USE_D1 ? "batch" : "transaction";
  const original = target[method];
  const restore = () => {
    target[method] = original;
  };

  target[method] = async (...args) => {
    const out = await original.apply(target, args);

    restore();
    await hook();

    return out;
  };

  return { restore };
}

/** Make every session delete fail, to prove the rest of a write rolls back. */
export async function refuseSessionDeletes(): Promise<() => Promise<void>> {
  if (USE_D1) {
    await db.execute(sql`
      CREATE TRIGGER refuse_session_delete BEFORE DELETE ON session
      BEGIN SELECT RAISE(ABORT, 'session delete refused'); END
    `);

    return async () => {
      await db.execute(sql`DROP TRIGGER refuse_session_delete`);
    };
  }
  await db.execute(sql`
    CREATE FUNCTION refuse_session_delete() RETURNS trigger AS $$
    BEGIN RAISE EXCEPTION 'session delete refused'; END;
    $$ LANGUAGE plpgsql
  `);
  await db.execute(sql`
    CREATE TRIGGER refuse_session_delete BEFORE DELETE ON session
    FOR EACH ROW EXECUTE FUNCTION refuse_session_delete()
  `);

  return async () => {
    await db.execute(sql`DROP TRIGGER refuse_session_delete ON session`);
    await db.execute(sql`DROP FUNCTION refuse_session_delete()`);
  };
}
