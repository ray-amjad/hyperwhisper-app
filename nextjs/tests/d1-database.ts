/**
 * A real D1 database for the tests that need one: wrangler's local platform
 * runs the same workerd SQLite that production D1 does, with its limits (100 bound
 * parameters, 50-byte LIKE patterns) and its batches. Nothing leaves the
 * process.
 */
import { readdirSync, readFileSync } from "node:fs";
import { after } from "node:test";
import { fileURLToPath } from "node:url";

import type { SQL } from "drizzle-orm";
import { drizzle } from "drizzle-orm/d1";
import { SQLiteSyncDialect } from "drizzle-orm/sqlite-core";
import { getPlatformProxy } from "wrangler";

import * as schema from "../src/db/schema";

const MIGRATIONS = new URL("../drizzle-d1/", import.meta.url);

/**
 * The tests' own raw SQL is written for Postgres. This rewrites the handful of
 * spellings they use; anything else fails loudly in SQLite. Application code
 * never comes through here.
 */
function toSqlite(text: string): string[] {
  const truncate = /^\s*TRUNCATE\s+([\s\S]+?)(?:\s+CASCADE)?\s*$/i.exec(text);

  if (truncate) {
    return truncate[1].split(",").map((table) => `DELETE FROM ${table.trim()}`);
  }

  return [
    text
      .replace(/::int\b/g, "")
      .replace(
        /now\(\) - interval '(\d+) hours'/g,
        "(cast(unixepoch('subsec') * 1000 as integer) - $1 * 3600000)",
      ),
  ];
}

interface Statement {
  bind(...values: unknown[]): Statement;
  all(): Promise<{ results: unknown[] }>;
  run(): Promise<unknown>;
  raw(): Promise<unknown[][]>;
}

interface D1 {
  prepare(text: string): Statement;
  batch(statements: Statement[]): Promise<unknown[]>;
}

/**
 * The binding is made asynchronously, but a harness has to register its module
 * mock while it is being evaluated. So this one starts the database on first
 * use, and hands every call through to it.
 */
function lazyD1(start: () => Promise<D1>): D1 {
  let started: Promise<D1> | undefined;
  const real = () => (started ??= start());
  const statements = new WeakMap<Statement, (d1: D1) => Statement>();

  const statement = (make: (d1: D1) => Statement): Statement => {
    const self: Statement = {
      bind: (...values) => statement((d1) => make(d1).bind(...values)),
      all: async () => make(await real()).all(),
      run: async () => make(await real()).run(),
      raw: async () => make(await real()).raw(),
    };

    statements.set(self, make);

    return self;
  };

  return {
    prepare: (text) => statement((d1) => d1.prepare(text)),
    batch: async (list) => {
      const d1 = await real();

      return d1.batch(list.map((s) => statements.get(s)!(d1)));
    },
  };
}

export function createD1() {
  let dispose: (() => Promise<void>) | undefined;

  after(() => dispose?.());
  const binding = lazyD1(async () => {
    const platform = await getPlatformProxy<{ DB: D1 }>({
      configPath: fileURLToPath(
        new URL("./fixtures/d1-wrangler.json", import.meta.url),
      ),
      persist: false,
    });

    dispose = platform.dispose;

    return platform.env.DB;
  });
  const db = drizzle(binding as unknown as Parameters<typeof drizzle>[0], {
    schema,
  });
  const dialect = new SQLiteSyncDialect();

  const execute = async (query: SQL): Promise<{ rows: unknown[] }> => {
    const { sql: text, params } = dialect.sqlToQuery(query);
    let rows: unknown[] = [];

    for (const statement of toSqlite(text)) {
      const result = await binding.prepare(statement).bind(...params).all();

      rows = result.results;
    }

    return { rows };
  };

  const migrate = async (): Promise<void> => {
    for (const file of readdirSync(MIGRATIONS).sort()) {
      if (!file.endsWith(".sql")) continue;
      const text = readFileSync(new URL(file, MIGRATIONS), "utf8");

      await binding.batch(
        text
          .split("--> statement-breakpoint")
          .map((statement) => binding.prepare(statement)),
      );
    }
  };

  return { binding, db: Object.assign(db, { execute }), migrate };
}
