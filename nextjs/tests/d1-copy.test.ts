/**
 * The two directions of the D1 move, end to end on real databases: Postgres
 * (PGlite) -> D1 with the program the gateway runs, and D1 -> Postgres with the
 * way back. The gateway's two tools are the only stand-ins.
 */
import "./d1-only";
import assert from "node:assert/strict";
import { before, test } from "node:test";

import { PGlite } from "@electric-sql/pglite";
import { drizzle } from "drizzle-orm/pglite";
import { migrate } from "drizzle-orm/pglite/migrator";

import { createD1 } from "./d1-database";
import { copyBack } from "../scripts/d1-copy/back";
import { build } from "../scripts/d1-copy/build";
import { tables } from "../scripts/d1-copy/tables";

const pg = new PGlite();
const d1 = createD1();

type Report = Record<string, Record<string, number>>;

/** Run `program.js` as the gateway does: a function body with `tools`. */
async function run(action: string, only: string[] = []): Promise<Report> {
  const tools = {
    planetscale: {
      execute_read_query: async (call: { input: { query: string } }) => ({
        structuredContent: { rows: (await pg.query(call.input.query)).rows },
      }),
    },
    cloudflare: {
      d1_query: async (call: {
        input: { body: { batch: Array<{ sql: string; params: string[] }> } };
      }) => ({
        structuredContent: {
          success: true,
          result: await d1.binding.batch(
            call.input.body.batch.map((s) =>
              d1.binding.prepare(s.sql).bind(...s.params),
            ),
          ),
        },
      }),
    },
  };
  const program = build(action, {}, only);
  const body = new Function("tools", `return (async () => {${program}})()`);

  return body(tools) as Promise<Report>;
}

/** Every row as the app could see it: milliseconds, not microseconds. */
async function snapshot(): Promise<Record<string, unknown[]>> {
  const out: Record<string, unknown[]> = {};

  for (const table of tables()) {
    const list = table.columns.map((c) => c.source).join(", ");
    const { rows } = await pg.query<{ r: unknown }>(
      `SELECT json_build_array(${list}) AS r FROM "${table.name}"
        ORDER BY ${table.key}::text COLLATE "C"`,
    );

    out[table.name] = rows.map((row) => row.r);
  }

  return out;
}

before(async () => {
  await migrate(drizzle(pg), {
    migrationsFolder: new URL("../drizzle", import.meta.url).pathname,
  });
  await d1.migrate();
  await pg.exec(`
    INSERT INTO "user" (id, name, email, email_verified, created_at)
      SELECT 'u' || n, 'O''Neil "' || n || '" é😀', 'u' || n || '@example.test',
        n % 2 = 0, now() - n * interval '1.000123 hours'
      FROM generate_series(1, 2500) n;
    INSERT INTO account_keys (user_id, key, email, stripe_customer_id)
      SELECT id, 'HW-' || id, email, CASE WHEN email_verified THEN 'cus_' || id END
      FROM "user";
    INSERT INTO device_validations (license_key_id, device_id)
      SELECT id, '0012' FROM account_keys;
    INSERT INTO credit_grants (user_id, source_type, source_id, original_amount,
        remaining_amount, expires_at)
      SELECT id, 'admin_manual', id, 5000, 4999.07, now() + interval '1 year'
      FROM "user";
    INSERT INTO credit_balances (user_id, balance) SELECT id, 0.1 FROM "user";
    INSERT INTO session (id, token, user_id, expires_at, sign_in_license_id)
      VALUES ('s1', 't1', 'u1', now(), gen_random_uuid());
    INSERT INTO blog_posts (external_id, slug, title, content_markdown,
        content_html, tags)
      SELECT 'e' || n, 's' || n, 't', repeat('é', 200000), '{"not": "json"',
        '["a", "b"]'
      FROM generate_series(1, 25) n;
    INSERT INTO stt_latency_samples (provider, fly_region, duration_bucket,
        latency_ms, ok, attempt) VALUES ('deepgram', 'iad', 'short', 5, false, 1);
  `);
});

test("a copy matches in every value, and compare finds a planted fault", async () => {
  await run("copy");
  for (const [name, result] of Object.entries(await run("compare"))) {
    assert.equal(result.source, result.target, name);
    assert.deepEqual(
      [result.missing, result.extra, result.changed, result.differentTotals],
      [0, 0, 0, 0],
      name,
    );
  }

  await d1.binding
    .prepare("UPDATE credit_grants SET remaining_amount = 1 WHERE user_id = 'u7'")
    .run();
  await d1.binding.prepare("DELETE FROM emails").run();
  const { credit_grants: grants } = await run("compare", ["credit_grants"]);

  assert.equal(grants.changed, 1);
  assert.ok(grants.differentTotals > 0);

  await run("empty");
  await run("copy");
});

test("the way back restores Postgres from D1, new writes included", async () => {
  const before = await snapshot();
  const readD1 = async (sql: string, params: string[]) =>
    (await d1.binding.prepare(sql).bind(...params).all())
      .results as Array<{ r: string }>;
  const query = (sql: string, params?: unknown[]) => pg.query(sql, params);

  await copyBack(readD1, query);
  assert.deepEqual(await snapshot(), before);

  await d1.binding
    .prepare("UPDATE credit_balances SET balance = 1234 WHERE user_id = 'u1'")
    .run();
  await d1.binding.prepare("DELETE FROM user WHERE id = 'u2'").run();
  const copied = await copyBack(readD1, query);

  assert.equal(copied.user, 2499);
  const { rows } = await pg.query(
    "SELECT balance::text FROM credit_balances WHERE user_id = 'u1'",
  );

  assert.deepEqual(rows, [{ balance: "12.34" }]);
});

test("a way back that fails leaves Postgres as it was", async () => {
  const before = await snapshot();
  let reads = 0;

  await assert.rejects(
    copyBack(
      async (sql, params) => {
        reads += 1;
        if (reads > 4) throw new Error("D1 went away");

        return (await d1.binding.prepare(sql).bind(...params).all())
          .results as Array<{ r: string }>;
      },
      (sql, params) => pg.query(sql, params),
    ),
    /D1 went away/,
  );
  assert.deepEqual(await snapshot(), before);
});

test("an amount too large to stay exact stops the copy", async () => {
  await pg.exec("BEGIN; UPDATE credit_grants SET original_amount = 10000000000.01");
  await assert.rejects(run("copy", ["credit_grants"]));
  await pg.exec("ROLLBACK");
});
