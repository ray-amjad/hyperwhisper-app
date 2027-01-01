/**
 * The limit on sign-in emails per address (`src/lib/sign-in-email-limit.ts`),
 * through the real Better Auth handler and a real database. Only the email
 * client is stubbed. `npm run test:d1` runs this file on D1 as well.
 */
import assert from "node:assert/strict";
import { beforeEach, test } from "node:test";

import { sql } from "drizzle-orm";

import { sha256Hex } from "../lib/shared/sha256";

import { db, migrateOnce, resetDatabase, seedUser } from "./credit-ledger-harness";
import { captureConsole, moduleMock, moduleUrl } from "./module-mock";

const ORIGIN = "http://localhost:3000";

process.env.SKIP_ENV_VALIDATION = "1";
process.env.CRON_SECRET = "cron-secret-for-tests";
process.env.BETTER_AUTH_URL = ORIGIN;
process.env.BETTER_AUTH_SECRET = "test-secret-for-sign-in-email-limit-0123456789";

const sent: Array<{ to: string; text: string }> = [];
let refuseSend = false;

moduleMock.module(moduleUrl("../lib/clients/email.ts"), {
  namedExports: {
    sendEmail: async (payload: { to: string; text: string }) => {
      if (refuseSend) {
        return { data: null, error: { code: "E_TEST", message: "refused" } };
      }
      sent.push(payload);

      return { data: { id: "test" }, error: null };
    },
    DEFAULT_FROM_EMAIL: "HyperWhisper <support@hyperwhisper.com>",
  },
});

const ADDRESS = "someone@example.test";

async function ask(
  email = ADDRESS,
  extraHeaders: Record<string, string> = {},
): Promise<Response> {
  const { auth } = await import("../src/lib/auth");

  return auth.handler(
    new Request(`${ORIGIN}/api/auth/sign-in/magic-link`, {
      method: "POST",
      headers: {
        "content-type": "application/json",
        origin: ORIGIN,
        ...extraHeaders,
      },
      body: JSON.stringify({ email, callbackURL: "/en/user/dashboard" }),
    }),
  );
}

async function statuses(count: number, email?: string): Promise<number[]> {
  const out: number[] = [];

  for (let i = 0; i < count; i += 1) out.push((await ask(email)).status);

  return out;
}

/** As if `minutes` had gone by for every address. */
async function pass(minutes: number): Promise<void> {
  await db.execute(
    sql.raw(
      `UPDATE sign_in_email_limits SET full_at = full_at - ${minutes * 60_000}`,
    ),
  );
}

async function storedHashes(): Promise<string[]> {
  const { rows } = await db.execute<{ email_hash: string }>(
    sql`SELECT email_hash FROM sign_in_email_limits`,
  );

  return rows.map((row) => row.email_hash);
}

beforeEach(async () => {
  await migrateOnce();
  await resetDatabase();
  sent.length = 0;
  refuseSend = false;
});

test("the sixth email in a row is refused, and the answer says what to do", async () => {
  assert.deepEqual(await statuses(5), [200, 200, 200, 200, 200]);
  const refused = await ask();

  assert.equal(refused.status, 429);
  const { code, message } = (await refused.json()) as Record<string, string>;

  assert.equal(code, "SIGN_IN_EMAIL_LIMIT");
  assert.match(message, /latest one, or wait 15 minutes/);
  assert.equal(sent.length, 5);
});

test("capitals do not make a new address, and another address is not affected", async () => {
  await statuses(5);
  assert.deepEqual(await statuses(1, "SomeOne@Example.TEST"), [429]);
  assert.deepEqual(await statuses(1, "other@example.test"), [200]);
});

test("requests at the same moment share one allowance", async () => {
  const all = await Promise.all(Array.from({ length: 12 }, () => ask()));

  assert.equal(all.filter((res) => res.status === 200).length, 5);
  assert.equal(sent.length, 5);
});

test("one more email each 15 minutes, and the whole allowance after 75", async () => {
  await statuses(5);
  await pass(14);
  assert.deepEqual(await statuses(1), [429]);
  await pass(1);
  assert.deepEqual(await statuses(2), [200, 429]);
  await pass(75);
  assert.deepEqual(await statuses(6), [200, 200, 200, 200, 200, 429]);
});

test("a link sent before the limit still signs its owner in", async () => {
  const { auth } = await import("../src/lib/auth");

  await statuses(6);
  const link = /https?:\/\/\S+\/magic-link\/verify\?\S+/.exec(sent[0].text)?.[0];

  assert.ok(link);
  const res = await auth.handler(new Request(link));

  assert.equal(res.status, 302);
  assert.match(res.headers.get("set-cookie") ?? "", /session_token=/);
});

test("the refusal is the same with and without an account", async () => {
  await seedUser("member");
  await statuses(5, "member@example.test");
  await statuses(5, "stranger@example.test");
  const [member, stranger] = [
    await ask("member@example.test"),
    await ask("stranger@example.test"),
  ];

  assert.equal(member.status, 429);
  assert.equal(stranger.status, 429);
  assert.equal(await member.text(), await stranger.text());
});

test("an email the provider refused does not count", async () => {
  refuseSend = true;
  assert.deepEqual(await statuses(6), [503, 503, 503, 503, 503, 503]);
  refuseSend = false;
  assert.deepEqual(await statuses(6), [200, 200, 200, 200, 200, 429]);
});

test("every send line has the same ipHash as the verify line, never the IP", async () => {
  const ip = "203.0.113.7";
  const from = { "cf-connecting-ip": ip };
  const recipientHash = sha256Hex(ADDRESS).slice(0, 12);
  const ipHash = sha256Hex(ip).slice(0, 12);
  const capture = captureConsole(["log", "error"]);

  try {
    refuseSend = true;
    await ask(ADDRESS, from);
    refuseSend = false;
    await ask(ADDRESS, from);
    for (let i = 0; i < 4; i += 1) await ask();
    await ask(ADDRESS, from);
  } finally {
    capture.restore();
  }

  const line = (outcome: string, hash: string | null) =>
    `log ${JSON.stringify({
      event: "auth.magic_link_send",
      outcome,
      recipientHash,
      ipHash: hash,
    })}`;
  assert.deepEqual(capture.lines, [
    `error sendMagicLink failed: email error code=E_TEST recipientHash=${recipientHash} ipHash=${ipHash} message=refused`,
    line("ok", ipHash),
    ...Array(4).fill(line("ok", null)),
    line("limited", ipHash),
  ]);
});

test("only the hash of the address is stored", async () => {
  await statuses(1);
  assert.deepEqual(await storedHashes(), [sha256Hex(ADDRESS)]);
});

test("the daily prune deletes a hash once its limit has reset, not before", async () => {
  const { GET } = await import("../src/server/http/api/internal/sessions/prune/route");

  await statuses(1);
  await pass(16);
  await statuses(1, "other@example.test");
  const res = await GET(
    new Request("https://hw.test/api/internal/sessions/prune", {
      headers: { authorization: "Bearer cron-secret-for-tests" },
    }),
  );

  assert.equal(res.status, 200);
  assert.deepEqual(await storedHashes(), [sha256Hex("other@example.test")]);
});

test("with no table, sign-in emails still go out", async () => {
  const warnings = captureConsole(["warn"]);

  await db.execute(
    sql`ALTER TABLE sign_in_email_limits RENAME TO sign_in_email_limits_gone`,
  );
  try {
    assert.deepEqual(await statuses(6), [200, 200, 200, 200, 200, 200]);
    assert.ok(
      warnings.lines.some((line) =>
        line.includes("Rate limit unavailable for sign-in email"),
      ),
    );
  } finally {
    warnings.restore();
    await db.execute(
      sql`ALTER TABLE sign_in_email_limits_gone RENAME TO sign_in_email_limits`,
    );
  }
});
