/**
 * Temporary test keys (`src/lib/temporary-keys.ts`), from the admin MCP tool to
 * the licence API, on a real database (`credit-ledger-harness.ts`: PGlite, or a
 * real D1 with DATABASE_MODE=d1). Only the env, Stripe and the rate limiters are faked.
 */
import assert from "node:assert/strict";
import { before, beforeEach, mock, test } from "node:test";
import { eq } from "drizzle-orm";

import { db, loadDbLayer, resetDatabase, seedUser } from "./credit-ledger-harness";
import { captureConsole, moduleMock, moduleUrl } from "./module-mock";
import { sha256Hex } from "../lib/shared/sha256";
import * as schema from "../src/db/schema";

const HOUR = 60 * 60 * 1000;
const CUSTOMER_KEY = "HW-CUST-0000-1111";
const INTERNAL_SECRET = "s";

moduleMock.module(moduleUrl("../src/env/server.mjs"), {
  namedExports: {
    env: { HYPERWHISPER_CLOUD_URLS: "https://cloud.test", HYPERWHISPER_INTERNAL_SECRET: INTERNAL_SECRET },
  },
});
moduleMock.module(moduleUrl("../lib/clients/stripe.ts"), { namedExports: { stripe: {} } });
const unlimited = { limit: async () => ({ success: true }) };

moduleMock.module(moduleUrl("../lib/rate-limit.ts"), {
  namedExports: {
    licenseValidateRateLimiter: unlimited,
    licenseValidateCloudRateLimiter: unlimited,
    licenseCreditsRateLimiter: unlimited,
  },
});

let L: Awaited<ReturnType<typeof loadDbLayer>>;
let callAdminTool: typeof import("../server/admin-mcp/tools").callAdminTool;
let validate: (req: Request) => Promise<Response>;
let readCredits: (req: Request) => Promise<Response>;
let spendCredits: (req: Request) => Promise<Response>;
let purged: string[] = [];

before(async () => {
  L = await loadDbLayer();
  ({ callAdminTool } = await import("../server/admin-mcp/tools"));
  ({ POST: validate } = await import("../src/server/http/api/license/validate/route"));
  ({ GET: readCredits, POST: spendCredits } = await import("../src/server/http/api/license/credits/route"));
  mock.method(globalThis, "fetch", async (_url: string, init: RequestInit) => {
    purged.push(JSON.parse(String(init.body)).account_key);

    return new Response("{}");
  });
});

beforeEach(async () => {
  purged = [];
  await resetDatabase();
});

async function tool(name: string, args: unknown) {
  const result = await callAdminTool(name, args);

  assert.ok(result);

  return { ...result, data: result.structuredContent as Record<string, any> };
}

const create = async () =>
  (await tool("create_temporary_key", { reason: "Dictation on the Linux app" })).data;

function post(path: string, body: unknown, headers?: Record<string, string>) {
  return new Request(`https://site.test${path}`, { method: "POST", body: JSON.stringify(body), headers });
}

/** A charge as HyperWhisper Cloud sends it. */
const charge = (body: unknown) =>
  post("/api/license/credits", body, { "x-internal-secret": INTERNAL_SECRET });

type Reply = Record<string, unknown>;
async function check(key: string) {
  const response = await validate(
    post("/api/license/validate", { license_key: key, include_credits: true }),
  );
  return (await response.json()) as Reply;
}

/** Time goes by: every stored moment moves back. (Postgres has its own clock.) */
async function pass(ms: number) {
  const back = (date: Date | null) => date && new Date(date.getTime() - ms);

  for (const table of [schema.accountKeys, schema.creditGrants]) {
    for (const row of await db.select().from(table)) {
      await db
        .update(table)
        .set({ createdAt: back(row.createdAt)!, expiresAt: back(row.expiresAt) })
        .where(eq(table.id, row.id));
    }
  }
}

test("a new key works for one hour with 500 credits, and says when it ends", async () => {
  const started = Date.now();
  const made = await create();
  const ends = Date.parse(made.expiresAt);

  assert.ok(ends >= started + HOUR && ends <= Date.now() + HOUR);
  const [stored] = await db.select().from(schema.accountKeys).where(eq(schema.accountKeys.key, made.accountKey));

  // The website finds a key by its fingerprint, so a test key has one from the start.
  assert.equal(stored.keyHash, sha256Hex(made.accountKey));
  assert.match(made.email, /^temporary-[0-9a-f-]{36}@test\.hyperwhisper\.invalid$/);

  const reply = await check(made.accountKey);

  assert.equal(reply.valid, true);
  assert.equal(reply.credits, 500);
  assert.equal(reply.expires_at, made.expiresAt);

  const spent = await (
    await spendCredits(charge({ license_key: made.accountKey, amount: 20 }))
  ).json() as Reply;

  assert.equal(spent.credits_remaining, 480);
  assert.equal(spent.expires_at, made.expiresAt);

  const balance = await readCredits(
    new Request("https://site.test/api/license/credits", {
      headers: { authorization: `Bearer ${made.accountKey}` },
    }),
  );

  assert.equal((await balance.json() as Reply).expires_at, made.expiresAt);
});

test("after its end the key is refused everywhere, and its credits are gone", async () => {
  const made = await create();

  await pass(HOUR + 1000);
  const { valid, error } = await check(made.accountKey);
  assert.deepEqual({ valid, error }, { valid: false, error: "License is expired" });
  const spend = await spendCredits(
    charge({ license_key: made.accountKey, amount: 1 }),
  );

  assert.equal(spend.status, 400);
  const row = await L.findAccountByKey(made.accountKey);

  assert.equal(row?.status, "expired");
  assert.equal(await L.getCreditBalance(row.userId), 0);
});

test("a customer's key has no end and no new field in the replies", async () => {
  await seedUser("u1");
  await db.insert(schema.accountKeys).values({ key: CUSTOMER_KEY, email: "u1@example.test", userId: "u1" });
  await pass(400 * 24 * HOUR);
  const reply = await check(CUSTOMER_KEY);

  assert.equal(reply.valid, true);
  assert.equal("expires_at" in reply, false);
});

test("ten keys a day, also when many are asked for at once", async () => {
  const results = await Promise.all(
    Array.from({ length: 14 }, () =>
      tool("create_temporary_key", { reason: "Load of the limit" }),
    ),
  );

  assert.equal(results.filter((r) => !r.isError).length, 10);
  assert.equal((await db.select().from(schema.accountKeys)).length, 10);
  assert.equal((await db.select().from(schema.user)).length, 10);
  assert.equal((await db.select().from(schema.creditGrants)).length, 10);

  // A switched off key still counts; a day later there is room again.
  await tool("revoke_temporary_key", { id: results.find((r) => !r.isError)!.data.id });
  assert.equal((await tool("create_temporary_key", { reason: "One more key" })).isError, true);
  await pass(24 * HOUR + 60_000);
  assert.equal((await tool("create_temporary_key", { reason: "One more key" })).isError, undefined);
});

test("a key can be switched off early, twice without harm, and the cloud is told", async () => {
  const made = await create();

  for (let i = 0; i < 2; i++) {
    const { data } = await tool("revoke_temporary_key", { id: made.id });

    assert.deepEqual(data, { id: made.id, status: "revoked" });
  }
  assert.deepEqual(purged, [made.accountKey, made.accountKey]);
  assert.equal((await check(made.accountKey)).error, "License is revoked");
});

test("switching off refuses a customer's key", async () => {
  await seedUser("u1");
  const [row] = await db
    .insert(schema.accountKeys)
    .values({ key: CUSTOMER_KEY, email: "u1@example.test", userId: "u1" })
    .returning();
  const { isError } = await tool("revoke_temporary_key", { id: row.id });

  assert.equal(isError, true);
  assert.deepEqual(purged, []);
  assert.equal((await check(CUSTOMER_KEY)).valid, true);
});

test("a temporary key cannot be topped up, replaced or used to get another key", async () => {
  const made = await create();
  const row = await L.findAccountByKey(made.accountKey);

  assert.ok(row);
  const owned = { id: row.id, userId: row.userId, email: row.email, expectedKey: row.key };

  assert.equal((await L.rotateAccountKey(owned)).status, "not_granted");
  assert.equal((await L.deleteAccountKey(owned)).status, "not_granted");
  assert.equal((await L.issueAccountKey(owned)).status, "no_live_key");
  const topUp = await tool("add_credits", {
    licenseKey: made.accountKey, credits: 1000, reason: "more", idempotencyKey: "top-up-1",
  });

  assert.equal(topUp.isError, true);
  assert.match(topUp.content[0].text, /temporary test key/);
  assert.equal(await L.getCreditBalance(row.userId), 500);
});

test("the log and the account name hold the masked reason, and never the key", async () => {
  const lines = captureConsole(["log", "warn", "error"]);
  let made: Record<string, any>;

  try {
    made = (await tool("create_temporary_key", {
      reason: "Test for someone@example.com with HW-AAAA-BBBB-CCCC",
    })).data;
  } finally {
    lines.restore();
  }
  const text = lines.lines.join("\n");

  assert.match(text, /admin\.mcp\.temporary_key\.create/);
  assert.equal(text.includes(made.accountKey), false);
  const [owner] = await db.select().from(schema.user).where(eq(schema.user.email, made.email));

  assert.equal(owner.name, "Test key: Test for [email] with [license-key]");
});

test("a missing, short or unknown argument is refused and nothing is made", async () => {
  for (const args of [{}, { reason: "short" }, { reason: "A good reason", email: "a@b.co" }]) {
    assert.equal((await tool("create_temporary_key", args)).isError, true);
  }
  assert.equal((await db.select().from(schema.accountKeys)).length, 0);
});
