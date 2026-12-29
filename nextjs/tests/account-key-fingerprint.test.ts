/**
 * Account Keys found by fingerprint (#2012), on the real migrations and the
 * real database layer (`credit-ledger-harness.ts`, Postgres or D1):
 *
 *  - every writer of a key fills its fingerprint and hint;
 *  - a row an older version of the site wrote (no fingerprint, or the one of a
 *    key it has since replaced) answers for its present key and no other;
 *  - the daily run repairs both, through its real route;
 *  - a page that shows only the start of a key can still replace or delete it.
 *
 * Every key is minted by the real generator at runtime; none is a real key.
 */
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { after, before, beforeEach, test } from "node:test";

import { eq } from "drizzle-orm";
import { NextRequest } from "next/server";

import {
  db,
  insertInPieces,
  loadDbLayer,
  resetDatabase,
  seedUser,
} from "./credit-ledger-harness";
import { consoleSilencer } from "./module-mock";
import * as schema from "../src/db/schema";

const SECRET = ["fingerprint", "test", "internal", "secret"].join("-");

process.env.SKIP_ENV_VALIDATION = "1";
process.env.HYPERWHISPER_INTERNAL_SECRET = SECRET;

const ROUTE = "../src/server/http/api/internal/account-keys/fingerprints/route.ts";
const PATH = "/api/internal/account-keys/fingerprints";

let L: Awaited<ReturnType<typeof loadDbLayer>>;
let GET: (request: NextRequest) => Promise<Response>;
let newKey: () => string;

const logLines: string[] = [];
const logging = consoleSilencer(["log", "warn", "error"], logLines);

const digest = (key: string) => createHash("sha256").update(key).digest("hex");
const mask = (key: string) => `${key.slice(0, 7)}…`;

before(async () => {
  L = await loadDbLayer();
  ({ GET } = await import(ROUTE));
  newKey = (await import("../lib/services/license-key")).generateLicenseKey;
});

beforeEach(async () => {
  await resetDatabase();
  await seedUser("u1");
  logLines.length = 0;
  logging.silence();
});

after(() => logging.restore());

const EMAIL = "u1@example.test";

async function insert(key: string) {
  const row = await L.insertAccountKey({ key, email: EMAIL, userId: "u1" });

  assert.ok(row);

  return row;
}

async function stored(id: string) {
  const [row] = await db
    .select()
    .from(schema.accountKeys)
    .where(eq(schema.accountKeys.id, id));

  return row;
}

async function assertFilled(id: string, key: string) {
  const row = await stored(id);

  assert.equal(row.key, key);
  assert.equal(row.keyHash, digest(key));
  assert.equal(row.keyHint, key.slice(0, 7));
}

/** Leaves a row as a version of the site without the columns writes it. */
const oldSite = (id: string, values: Partial<typeof schema.accountKeys.$inferInsert>) =>
  db.update(schema.accountKeys).set(values).where(eq(schema.accountKeys.id, id));

const missingLines = () =>
  logLines.filter((line) => line.includes("account_key.fingerprint_missing"));

const run = async (headers: Record<string, string> = { "x-internal-secret": SECRET }) => {
  const response = await GET(new NextRequest(`http://localhost${PATH}`, { headers }));

  return { status: response.status, body: await response.json() };
};

test("every way a key is made fills its fingerprint and hint", async () => {
  const first = await insert(newKey());

  await assertFilled(first.id, first.key);

  const issued = await L.issueAccountKey({ userId: "u1", email: EMAIL });

  assert.ok(issued.status === "issued");
  await assertFilled(issued.license.id, issued.license.key);

  const rotated = await L.rotateAccountKey({
    id: first.id,
    userId: "u1",
    email: EMAIL,
    expectedKey: first.key,
  });

  assert.ok(rotated.status === "rotated");
  assert.notEqual(rotated.license.key, first.key);
  await assertFilled(first.id, rotated.license.key);

  const provisioned = await L.provisionAccountKeyForEmail("new@example.test");

  await assertFilled(provisioned.id, provisioned.key);
});

test("a key is found by its fingerprint, trimmed, case kept", async () => {
  const row = await insert(newKey());

  await insert(newKey());

  assert.equal((await L.findAccountByKey(row.key))?.id, row.id);
  assert.equal((await L.findAccountByKey(`  ${row.key}\n`))?.id, row.id);
  for (const other of [row.key.toLowerCase(), mask(row.key), digest(row.key), "", newKey()]) {
    assert.equal(await L.findAccountByKey(other), null);
  }
  assert.deepEqual(missingLines(), []);
});

test("a key with no fingerprint yet still works, and the log names its row only", async () => {
  const row = await insert(newKey());

  await oldSite(row.id, { keyHash: null, keyHint: null });

  assert.equal((await L.findAccountByKey(row.key))?.id, row.id);
  assert.equal(missingLines().length, 1);
  assert.ok(missingLines()[0].includes(row.id));
  assert.ok(!logLines.join("\n").includes(row.key));
  assert.ok(!logLines.join("\n").includes(digest(row.key)));
});

test("a key an older version replaced stays dead, though its fingerprint is left behind", async () => {
  const old = newKey();
  const row = await insert(old);
  const next = newKey();

  await oldSite(row.id, { key: next });

  assert.equal((await stored(row.id)).keyHash, digest(old));
  assert.equal(await L.findAccountByKey(old), null);
  assert.equal((await L.findAccountByKey(next))?.id, row.id);
});

test("the daily run fills what is missing, repairs what is old, and then has nothing to do", async () => {
  const good = await insert(newKey());
  const missing = await insert(newKey());
  const wrong = await insert(newKey());
  const next = newKey();

  await oldSite(missing.id, { keyHash: null, keyHint: null });
  await oldSite(wrong.id, { key: next });

  assert.deepEqual(await run(), {
    status: 200,
    body: { checked: 3, missing: 1, wrong: 1, updated: 2 },
  });
  await assertFilled(good.id, good.key);
  await assertFilled(missing.id, missing.key);
  await assertFilled(wrong.id, next);

  assert.deepEqual((await run()).body, { checked: 3, missing: 0, wrong: 0, updated: 0 });
  assert.equal((await L.findAccountByKey(next))?.id, wrong.id);
  assert.deepEqual(missingLines(), []);
  // Neither the reply nor the log may carry a key.
  for (const key of [good.key, missing.key, wrong.key, next]) {
    assert.ok(!logLines.join("\n").includes(key));
  }
});

test("the daily run reads past one page of rows", async () => {
  const keys = Array.from({ length: 510 }, newKey);

  await insertInPieces(
    keys.map((key) => ({ key, email: EMAIL, userId: "u1" })),
    (piece) => db.insert(schema.accountKeys).values(piece),
  );

  assert.deepEqual((await run()).body, { checked: 510, missing: 510, wrong: 0, updated: 510 });
  const rows = await db.select().from(schema.accountKeys);

  assert.equal(rows.length, 510);
  assert.ok(rows.every((row) => row.keyHash === digest(row.key) && row.keyHint === row.key.slice(0, 7)));
});

test("the daily run refuses a caller without the secret", async () => {
  const row = await insert(newKey());

  await oldSite(row.id, { keyHash: null });

  for (const headers of [{}, { "x-internal-secret": "wrong" }, { authorization: "Bearer wrong" }]) {
    assert.deepEqual(await run(headers as Record<string, string>), {
      status: 401,
      body: { error: "Unauthorized" },
    });
  }
  assert.equal((await stored(row.id)).keyHash, null);
});

test("a page that shows only the start of a key can replace it, once", async () => {
  const row = await insert(newKey());
  const input = { id: row.id, userId: "u1", email: EMAIL, expectedKey: mask(row.key) };
  const reply = await L.rotateAccountKey(input);

  assert.ok(reply.status === "rotated");
  // The cloud is told which key to forget: the whole old one, not the mask.
  assert.equal(reply.previousKey, row.key);
  assert.equal(await L.findAccountByKey(row.key), null);
  assert.equal((await L.findAccountByKey(reply.license.key))?.id, row.id);

  // The page still shows the old start: it must reload first.
  assert.equal((await L.rotateAccountKey(input)).status, "stale");
  for (const expectedKey of ["", "…", "HW-…", reply.license.key.slice(0, 7), digest(reply.license.key)]) {
    assert.equal((await L.rotateAccountKey({ ...input, expectedKey })).status, "stale", expectedKey);
  }
  // A page opened before the site hid keys sends the whole key.
  assert.equal(
    (await L.rotateAccountKey({ ...input, expectedKey: reply.license.key })).status,
    "rotated",
  );
});

test("a page that shows only the start of a key can delete it", async () => {
  const row = await insert(newKey());

  await insert(newKey());
  const input = { id: row.id, userId: "u1", email: EMAIL };

  assert.equal((await L.deleteAccountKey({ ...input, expectedKey: "HW-ZZZZ…x" })).status, "stale");
  assert.equal((await L.deleteAccountKey({ ...input, expectedKey: mask(row.key) })).status, "deleted");
});

test("the hint never gives away more than a third of a key", async () => {
  const { accountKeyHint, maskAccountKey } = await import("@/src/lib/account-key-fingerprint");

  assert.equal(maskAccountKey("HW-ABCD-EFGH-IJKL-MNOP"), "HW-ABCD…");
  assert.equal(accountKeyHint("ABCDEF"), "AB");
  assert.equal(accountKeyHint("AB"), "");
});
