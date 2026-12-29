/**
 * What the shared suites do not reach on D1: the schema twin itself, the
 * queries that are written twice, D1's own limits, and races on credits and
 * keys. Runs on a real D1 (`d1-database.ts`) under plain `npm test` too.
 */
import "./d1-only";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { createRequire } from "node:module";
import { before, beforeEach, describe, test } from "node:test";

import { getTableConfig, type SQLiteTable } from "drizzle-orm/sqlite-core";
import { NextRequest } from "next/server";

import {
  cachedBalance,
  db,
  grantsBySource,
  insertInPieces,
  loadDbLayer,
  resetDatabase,
  seedGrant,
  seedUser,
} from "./credit-ledger-harness";
import { moduleMock, moduleUrl } from "./module-mock";
import { dbErrorCode, dbErrorConstraint } from "../lib/shared/db-error";
import { fromHundredths, toHundredths } from "../src/db/d1/hundredths";
import * as d1Schema from "../src/db/d1/schema";
import * as schema from "../src/db/schema";

const SECRET = ["d1", "routes", "secret"].join("-");

process.env.SKIP_ENV_VALIDATION = "1";
process.env.HYPERWHISPER_INTERNAL_SECRET = SECRET;
process.env.OUTRANK_WEBHOOK_TOKEN = SECRET;

const allow = {
  limit: async () => ({ success: true, reset: Date.now() + 60_000 }),
};

moduleMock.module(moduleUrl("../lib/rate-limit.ts"), {
  namedExports: { latencyIngestRateLimiter: allow },
});
moduleMock.module(moduleUrl("../workers/middleware/edge-cache.ts"), {
  namedExports: { expirePage: async () => true },
});

// `src/content/blog.ts` imports it; outside the bundler it only throws.
const nodeModule = createRequire(import.meta.url)("node:module") as {
  _load: (request: string, ...rest: unknown[]) => unknown;
};
const load = nodeModule._load;
nodeModule._load = function (request, ...rest) {
  return request === "server-only" ? {} : load.call(this, request, ...rest);
};

const DAY = 24 * 60 * 60 * 1000;
let L: Awaited<ReturnType<typeof loadDbLayer>>;

before(async () => {
  L = await loadDbLayer();
});

beforeEach(async () => {
  await resetDatabase();
  await db.delete(schema.sttLatencySamples);
  await db.delete(schema.blogPosts);
});

describe("credit amounts as hundredths", () => {
  test("round as numeric(20,2) does, on the decimal text", () => {
    const cases: Array<[string | number, number]> = [
      ["12.5", 1250],
      ["1.005", 101],
      ["1.004999", 100],
      ["-1.005", -101],
      [0.1 + 0.2, 30],
      [2.78e-17, 0],
      [5000, 500000],
      ["0", 0],
    ];

    for (const [value, stored] of cases) {
      assert.equal(toHundredths(value), stored, String(value));
    }
    assert.equal(fromHundredths(1250), "12.50");
    assert.throws(() => toHundredths("NaN"));
    assert.throws(() => toHundredths("abc"));
  });
});

describe("the D1 schema is the Postgres schema", () => {
  interface Snapshot {
    tables: Record<
      string,
      {
        name: string;
        columns: Record<string, { notNull: boolean; primaryKey: boolean }>;
        indexes: Record<string, { isUnique: boolean }>;
        uniqueConstraints: Record<string, unknown>;
        foreignKeys: Record<string, { onDelete: string; tableTo: string }>;
      }
    >;
  }
  const folder = new URL("../drizzle/meta/", import.meta.url);
  const read = (file: string) =>
    JSON.parse(readFileSync(new URL(file, folder), "utf8"));
  const { entries } = read("_journal.json") as { entries: { idx: number }[] };
  const last = String(entries[entries.length - 1].idx).padStart(4, "0");
  const postgres = read(`${last}_snapshot.json`) as Snapshot;
  const twins = new Map(
    Object.values(d1Schema).map((table) => {
      const config = getTableConfig(table as SQLiteTable);

      return [config.name, config] as const;
    }),
  );

  test("no table is missing on either side", () => {
    assert.deepEqual(
      Array.from(twins.keys()).sort(),
      Object.values(postgres.tables)
        .map((table) => table.name)
        .sort(),
    );
  });

  for (const table of Object.values(postgres.tables)) {
    test(`${table.name}: same columns, unique keys, indexes and cascades`, () => {
      const twin = twins.get(table.name)!;

      assert.deepEqual(
        Object.fromEntries(
          twin.columns.map((c) => [c.name, c.notNull || c.primary]),
        ),
        Object.fromEntries(
          Object.entries(table.columns).map(([name, c]) => [
            name,
            c.notNull || c.primaryKey,
          ]),
        ),
      );
      const twinNames = [
        ...twin.indexes.map((i) => i.config.name),
        ...twin.columns.filter((c) => c.isUnique).map((c) => c.uniqueName),
      ];

      for (const name of [
        ...Object.keys(table.indexes),
        ...Object.keys(table.uniqueConstraints),
      ]) {
        assert.ok(twinNames.includes(name), `missing ${name}`);
      }
      assert.deepEqual(
        twin.foreignKeys.map((key) => key.onDelete).sort(),
        Object.values(table.foreignKeys)
          .map((key) => key.onDelete)
          .sort(),
      );
    });
  }
});

describe("races", () => {
  test("parallel spends never take the same credits twice", async () => {
    await seedUser("u1");
    await seedGrant({ userId: "u1", sourceId: "a", amount: 30 });
    await seedGrant({ userId: "u1", sourceId: "b", amount: 70 });

    const spends = await Promise.all(
      Array.from({ length: 30 }, () => L.spendCreditGrantsByProvenance("u1", 7)),
    );

    // 30 x 7 wants 210 of 100: exactly 100 is handed out, no more, no less.
    assert.equal(
      spends.reduce((sum, s) => sum + Math.round(s.deductedAmount * 100), 0),
      10_000,
    );
    assert.equal(await cachedBalance("u1"), 0);
    for (const grant of Array.from((await grantsBySource("u1")).values())) {
      assert.equal(grant.remaining, 0);
      assert.equal(grant.status, "spent");
    }
  });

  test("a spend and a refund of the same pack never go below zero", async () => {
    await seedUser("u1");
    await seedGrant({
      userId: "u1",
      sourceType: "stripe_credit_pack",
      sourceId: "cs_1",
      amount: 100,
    });
    const refund = { sourceType: "stripe_credit_pack", sourceId: "cs_1" } as const;
    const [spend, first, second] = await Promise.all([
      L.spendCreditGrantsByProvenance("u1", 40),
      L.refundCreditGrant(refund),
      L.refundCreditGrant(refund),
    ]);

    assert.equal(spend.deductedAmount + first.removedAmount + second.removedAmount, 100);
    assert.deepEqual([first.status, second.status].sort(), ["duplicate", "processed"]);
    assert.equal(await L.getCreditBalance("u1"), 0);
  });

  test("the same Stripe event delivered eight times at once grants once", async () => {
    await seedUser("u1");
    const results = await Promise.all(
      Array.from({ length: 8 }, () =>
        L.grantCreditsForStripeEvent({
          eventId: "evt_1",
          eventType: "checkout.session.completed",
          stripeObjectId: "cs_1",
          userId: "u1",
          creditAmount: 5000,
        }),
      ),
    );

    assert.equal(results.filter((r) => r === "processed").length, 1);
    assert.equal(await L.getCreditBalance("u1"), 5000);
  });

  test("two tabs cannot delete the last two keys, or pass the key cap", async () => {
    await seedUser("u1");
    const email = "u1@example.test";
    const keys = [0, 1].map((n) => ({
      id: crypto.randomUUID(),
      key: `HW-RACE-${n}`,
      userId: "u1",
      email,
    }));

    await db.insert(schema.accountKeys).values(keys);
    const deletes = await Promise.all(
      keys.map((k) =>
        L.deleteAccountKey({ id: k.id, userId: "u1", email, expectedKey: k.key }),
      ),
    );

    assert.deepEqual(deletes.map((d) => d.status).sort(), ["deleted", "last_key"]);

    const issues = await Promise.all(
      Array.from({ length: 9 }, () => L.issueAccountKey({ userId: "u1", email })),
    );

    // One key is left and five is the cap.
    assert.equal(issues.filter((i) => i.status === "issued").length, 4);
    assert.equal(issues.filter((i) => i.status === "cap_reached").length, 5);
  });
});

describe("D1's limits and errors", () => {
  test("a search longer than D1's 50-byte LIKE limit still finds the customer", async () => {
    await seedUser("u1");
    const email = `${"a".repeat(60)}_%@example.test`;

    await db.insert(schema.accountKeys).values({ key: "HW-L", userId: "u1", email });
    const found = await L.getAccountKeyCustomerPage({
      search: email.toUpperCase(),
      page: 1,
      pageSize: 50,
    });

    assert.deepEqual(found.userIds, ["u1"]);
  });

  test("a list of more than 100 ids is one statement", async () => {
    await seedUser("u1");
    const ids = ["u1", ...Array.from({ length: 250 }, (_, i) => `none-${i}`)];

    assert.equal((await L.getUsersByIds(ids)).size, 1);
    assert.equal((await L.getCreditBalancesForUsers(ids)).size, 251);
  });

  test("a unique violation reads as Postgres's 23505 with the same name", async () => {
    await seedUser("u1");
    await seedUser("u2");
    await assert.rejects(
      L.updateCustomerEmail("u2", "u1@example.test"),
      (error: unknown) => {
        assert.equal(dbErrorCode(error), "23505");
        assert.equal(dbErrorConstraint(error), "user_email_unique");

        return true;
      },
    );
  });
});

describe("latency", () => {
  /** percentile_cont, straight from its definition. */
  function percentile(values: number[], q: number): number {
    const sorted = [...values].sort((a, b) => a - b);
    const at = (sorted.length - 1) * q;
    const low = sorted[Math.floor(at)];
    const high = sorted[Math.ceil(at)];

    return low + (high - low) * (at - Math.floor(at));
  }

  test("the ingest route stores a full report of 20 samples", async () => {
    const { POST } = await import("@/app/api/internal/latency/route");
    const { MAX_SAMPLES_PER_REQUEST } = await import(
      "@/app/api/internal/latency/validation"
    );
    const samples = Array.from({ length: MAX_SAMPLES_PER_REQUEST }, (_, i) => ({
      provider: "deepgram",
      model: i % 2 ? undefined : "nova-3",
      flyRegion: "iad",
      audioSeconds: 5,
      latencyMs: 100 + i,
      ok: i !== 3,
      failureKind: i === 3 ? "timeout" : undefined,
      attempt: 1,
    }));
    const response = await POST(
      new NextRequest("https://hw.test/api/internal/latency", {
        method: "POST",
        headers: { "x-internal-secret": SECRET },
        body: JSON.stringify({ samples }),
      }),
    );
    const body = (await response.json()) as { inserted?: number };

    assert.equal(response.status, 200, JSON.stringify(body));
    assert.equal(body.inserted, MAX_SAMPLES_PER_REQUEST);
    const rows = await db.select().from(schema.sttLatencySamples);
    const failed = rows.filter((row) => !row.ok);

    assert.equal(rows.length, MAX_SAMPLES_PER_REQUEST);
    assert.equal(failed.length, 1);
    assert.equal(failed[0].failureKind, "timeout");
    assert.equal(failed[0].audioSeconds, null);
    assert.equal(rows[0].createdAt.getTime() % (60 * 60 * 1000), 0);
  });

  test("the public page's numbers match percentile_cont at both levels", async () => {
    const { aggregateLatency } = await import("@/src/lib/d1/latency");
    const now = Date.now();
    const rows = Array.from({ length: 400 }, (_, i) => ({
      provider: ["a1", "a2", "b"][i % 3],
      model: i % 5 === 0 ? null : `m${i % 2}`,
      flyRegion: i % 4 ? "iad" : "nrt",
      durationBucket: i % 10 ? "short" : "long",
      latencyMs: (i * 7919) % 5000,
      ok: i % 11 !== 0,
      attempt: 1,
      createdAt: new Date(now - (i % 4 ? 1 : 30) * DAY),
    }));

    await insertInPieces(rows, (piece) =>
      db.insert(schema.sttLatencySamples).values(piece),
    );
    const result = await aggregateLatency({
      bucket: "short",
      since: new Date(now - 90 * DAY),
      recentSince: new Date(now - 14 * DAY),
      vendors: { a1: "A", a2: "A" },
      retired: ["none"],
    });

    let seen = 0;

    for (const cell of result) {
      const members = rows.filter(
        (row) =>
          row.durationBucket === "short" &&
          row.flyRegion === cell.region &&
          (row.provider === "b" ? "b" : "A") === cell.vendor &&
          (cell.provider === null ||
            (row.provider === cell.provider && row.model === cell.model)),
      );
      const times = members.map((row) => row.latencyMs);

      assert.equal(Number(cell.samples), members.length);
      if (cell.provider === null) seen += members.length;
      for (const [name, q] of [["p50", 0.5], ["p95", 0.95], ["p99", 0.99]] as const) {
        assert.ok(Math.abs(Number(cell[name]) - percentile(times, q)) < 1e-6);
      }
      const failures = members.filter((row) => !row.ok).length;

      assert.ok(Math.abs(Number(cell.errorRate) - failures / members.length) < 1e-9);
      assert.equal(cell.recent, cell.region === "iad");
    }
    assert.equal(seen, 360);
  });

  test("both daily prunes delete the expired rows only", async () => {
    await seedUser("u1");
    const sample = {
      provider: "deepgram",
      flyRegion: "iad",
      durationBucket: "short",
      latencyMs: 1,
      ok: true,
      attempt: 1,
    };

    await db.insert(schema.sttLatencySamples).values([
      { ...sample, createdAt: new Date(Date.now() - 366 * DAY) },
      { ...sample, createdAt: new Date(Date.now() - 364 * DAY) },
    ]);
    await db.insert(schema.session).values(
      [-1, 1].map((days) => ({
        id: `s${days}`,
        token: `t${days}`,
        userId: "u1",
        expiresAt: new Date(Date.now() + days * DAY),
      })),
    );
    for (const { GET } of [
      await import("@/src/server/http/api/internal/latency/prune/route"),
      await import("@/src/server/http/api/internal/sessions/prune/route"),
    ]) {
      const response = await GET(
        new NextRequest("https://hw.test/prune", {
          headers: { "x-internal-secret": SECRET },
        }),
      );

      assert.equal(((await response.json()) as { deleted: number }).deleted, 1);
    }
    assert.equal((await db.select().from(schema.sttLatencySamples)).length, 1);
    assert.deepEqual(
      (await db.select().from(schema.session)).map((row) => row.id),
      ["s1"],
    );
  });
});

describe("blog", () => {
  test("the webhook stores a post, updates it, and the blog reads it", async () => {
    const { POST } = await import("@/src/server/http/api/webhooks/add-blog-post/route");
    const { getBlogPost, getBlogPosts } = await import("@/src/content/blog");
    const publish = (title: string) =>
      POST(
        new NextRequest("https://hw.test/api/webhooks/add-blog-post", {
          method: "POST",
          headers: { authorization: `Bearer ${SECRET}` },
          body: JSON.stringify({
            event_type: "publish_articles",
            data: {
              articles: [
                {
                  id: "ext-1",
                  title,
                  slug: "a-d1-post",
                  content_markdown: "Hello",
                  content_html: "<p>Hello</p>",
                  tags: ["one", "two"],
                  created_at: "2026-12-01T10:00:00.000Z",
                },
              ],
            },
          }),
        }),
      );

    assert.equal((await publish("First")).status, 200);
    assert.equal((await publish("Second")).status, 200);
    const post = await getBlogPost("a-d1-post");

    assert.equal(post?.frontMatter.title, "Second");
    assert.deepEqual(post?.frontMatter.tags, ["one", "two"]);
    assert.equal(post?.frontMatter.date, "2026-12-01T10:00:00.000Z");
    assert.ok((await getBlogPosts()).some((p) => p.slug === "a-d1-post"));
  });
});
