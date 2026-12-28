/** The few query-builder pieces that differ between Postgres and D1. */
import { ilike, inArray, sql, type Column, type SQL } from "drizzle-orm";

import { USE_D1 } from "./backend";

/**
 * Escapes `\`, `%` and `_` so a user's text matches itself literally inside
 * a LIKE / ILIKE pattern (Postgres's default escape character is `\`).
 */
export function escapeLikePattern(text: string): string {
  return text.replace(/[\\%_]/g, (ch) => `\\${ch}`);
}

/**
 * `column` contains `text`, case-insensitive, taken literally. D1 refuses a
 * LIKE pattern over 50 bytes, which a long email address reaches, so it gets
 * `instr`. SQLite's `lower` folds ASCII only; Postgres folds every letter.
 */
export function containsText(column: Column, text: string): SQL {
  return USE_D1
    ? sql`instr(lower(${column}), lower(${text})) > 0`
    : ilike(column, `%${escapeLikePattern(text)}%`);
}

/**
 * `column IN (values)`. D1 allows 100 bound parameters in a statement, so the
 * list goes in as one JSON parameter there.
 */
export function inList(column: Column, values: string[]): SQL {
  return USE_D1
    ? sql`${column} in (select value from json_each(${JSON.stringify(values)}))`
    : inArray(column, values);
}

/** Rows a non-returning write changed: `rowCount` in pg, `meta.changes` in D1. */
export function rowsAffected(result: unknown): number {
  const { rowCount, meta } = result as {
    rowCount?: number | null;
    meta?: { changes?: number };
  };

  return rowCount ?? meta?.changes ?? 0;
}
