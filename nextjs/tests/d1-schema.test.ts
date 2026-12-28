/**
 * The two schemas say the same thing: same tables, same columns, same nulls,
 * same JavaScript values. A column added to one only would fail on the day the
 * site changes database, and the copy would leave it behind.
 */
import "./postgres-only";
import assert from "node:assert/strict";
import { test } from "node:test";

import { getTableColumns, is } from "drizzle-orm";
import { getTableConfig, PgTable } from "drizzle-orm/pg-core";
import {
  getTableConfig as getD1Config,
  type SQLiteTable,
} from "drizzle-orm/sqlite-core";

import { tables as copyTables } from "../scripts/d1-copy/tables";
import * as d1 from "../src/db/d1/schema";
import * as postgres from "../src/db/schema";

const pgTables = new Map(
  (Object.values(postgres) as unknown[])
    .filter((value): value is PgTable => is(value, PgTable))
    .map((table) => [getTableConfig(table).name, table]),
);
const d1Tables = new Map(
  (Object.values(d1) as SQLiteTable[]).map((table) => [
    getD1Config(table).name,
    table,
  ]),
);

type Columns = Record<
  string,
  { name: string; notNull: boolean; primary: boolean }
>;

function describe(columns: Columns) {
  return Object.fromEntries(
    Object.entries(columns).map(([key, c]) => [
      key,
      { name: c.name, notNull: c.notNull, primary: c.primary },
    ]),
  );
}

test("both schemas have the same tables", () => {
  assert.ok(pgTables.size > 0);
  assert.deepEqual(Array.from(d1Tables.keys()).sort(), Array.from(pgTables.keys()).sort());
});

for (const [name, table] of Array.from(pgTables)) {
  test(`${name}: same columns on both databases`, () => {
    assert.deepEqual(
      describe(getTableColumns(d1Tables.get(name)!)),
      describe(getTableColumns(table)),
    );
  });

  test(`${name}: the way back casts exactly the uuid columns to uuid`, () => {
    const uuids = getTableConfig(table)
      .columns.filter((c) => c.getSQLType() === "uuid")
      .map((c) => c.name);
    const cast = copyTables()
      .find((t) => t.name === name)!
      .columns.filter((c) => c.back("x") === "x::uuid")
      .map((c) => c.name);

    assert.deepEqual(cast.sort(), uuids.sort());
  });
}
