/**
 * The tables of the D1 move, parents first, with each column's conversion in
 * both directions. All of it comes from `src/db/d1/schema.ts`.
 */
import { getTableConfig, type SQLiteTable } from "drizzle-orm/sqlite-core";

import * as d1 from "../../src/db/d1/schema";

/** Rows a page: a page has to come back well inside the gateway's 50 seconds. */
const PAGE: Record<string, number> = { blog_posts: 20, stt_latency_samples: 5000 };

interface Conversion {
  /** Reads the Postgres column as the value D1 stores. */
  source: string;
  /** Turns that value, given as a text expression, back into the column. */
  back: (value: string) => string;
}

function conversion(column: {
  name: string;
  columnType: string;
  isUuid: boolean;
}): Conversion {
  const name = `"${column.name}"`;

  switch (column.columnType) {
    // Postgres keeps microseconds; the app only ever saw milliseconds.
    case "SQLiteTimestamp":
      return {
        source: `floor(extract(epoch from ${name}) * 1000)::bigint`,
        back: (value) => `to_timestamp(${value}::numeric / 1000)`,
      };
    case "SQLiteCustomColumn":
      return {
        // Far past any real balance, and far below where JavaScript numbers stop
        // being exact to a hundredth: fail, not round.
        source: `CASE WHEN abs(${name} * 100) > 1000000000000
          THEN (1 / (${name} - ${name}))::bigint
          ELSE (${name} * 100)::bigint END`,
        back: (value) => `${value}::numeric / 100`,
      };
    case "SQLiteBoolean":
      return {
        source: `${name}::int`,
        back: (value) => `${value}::int::boolean`,
      };
    case "SQLiteInteger":
      return { source: name, back: (value) => `${value}::int` };
    case "SQLiteTextJson":
      return { source: `${name}::text`, back: (value) => `${value}::jsonb` };
    default:
      return {
        source: `${name}::text`,
        back: (value) => (column.isUuid ? `${value}::uuid` : value),
      };
  }
}

/** The uuid columns of Postgres; every other id there is text. */
function isUuid(column: { name: string; hasDefault: boolean }): boolean {
  return (
    column.name === "license_key_id" ||
    column.name === "sign_in_license_id" ||
    (column.name === "id" && column.hasDefault)
  );
}

/** Tables other tables point at go in first, in this order. */
const PARENTS = ["user", "account_keys"];

function rank(name: string): number {
  const at = PARENTS.indexOf(name);

  return at === -1 ? PARENTS.length : at;
}

export function tables() {
  const all = Object.values(d1).map((table) => {
    const { name, columns } = getTableConfig(table as SQLiteTable);

    return {
      name,
      key: columns.find((c) => c.primary)!.name,
      page: PAGE[name] ?? 2000,
      columns: columns.map((c) => ({
        name: c.name,
        ...conversion({
          name: c.name,
          columnType: c.columnType,
          isUuid: isUuid(c),
        }),
        number: c.getSQLType() === "integer",
      })),
    };
  });

  return all.sort((a, b) => rank(a.name) - rank(b.name));
}
