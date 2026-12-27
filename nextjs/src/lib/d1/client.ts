/**
 * Atomic writes on D1. D1 has no `BEGIN`: a transaction cannot stay open while
 * the Worker thinks. What it has is `batch`: a fixed list of statements that
 * runs as one transaction, one batch at a time for the whole database, and
 * rolls back as a whole when a statement fails.
 *
 * So the Postgres pattern "lock the row, read it, decide, write" becomes "write
 * with the decision inside the WHERE clause". Two rules keep that right:
 *
 *  - Every statement of a batch carries its own condition. A later statement
 *    tells that an earlier one took effect by looking for the id or key this
 *    call generated, which no other call can have written.
 *  - Nothing read before the batch may decide a write. It may only pick a
 *    candidate value (a fresh key) or explain a refusal afterwards.
 */
import type { SQL } from "drizzle-orm";
import { SQLiteSyncDialect } from "drizzle-orm/sqlite-core";

import { db } from "@/src/db";
import { READ_ONLY, WRITES_PAUSED } from "@/src/db/backend";

export type Row = Record<string, unknown>;

interface D1Statement {
  bind(...values: unknown[]): D1Statement;
}

interface D1Client {
  prepare(query: string): D1Statement;
  batch(statements: D1Statement[]): Promise<Array<{ results?: Row[] }>>;
}

const dialect = new SQLiteSyncDialect();

/**
 * A failed batch, in drizzle's shape (`query`, `params`, `cause`), so
 * `lib/shared/db-error.ts` redacts it like any other failed query.
 */
class D1BatchError extends Error {
  readonly params: unknown[] = [];

  constructor(
    readonly query: string,
    cause: unknown,
  ) {
    super("Failed D1 batch", { cause });
  }
}

const WRITES = /\b(INSERT|UPDATE|DELETE)\b/;

/** Run `statements` as one transaction. Returns each statement's rows. */
export async function runBatch(statements: SQL[]): Promise<Row[][]> {
  const client = (db as unknown as { $client: D1Client }).$client;
  const queries = statements.map((statement) => dialect.sqlToQuery(statement));

  if (READ_ONLY && queries.some((query) => WRITES.test(query.sql))) {
    throw new Error(WRITES_PAUSED);
  }

  try {
    const results = await client.batch(
      queries.map(({ sql, params }) => client.prepare(sql).bind(...params)),
    );

    return results.map((result) => result.results ?? []);
  } catch (error) {
    throw new D1BatchError(queries.map((q) => q.sql).join(";\n"), error);
  }
}
