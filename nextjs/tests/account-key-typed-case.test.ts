/**
 * What a person types is not always what is stored, on the real migrations and
 * the real database layer (`credit-ledger-harness.ts`, Postgres or D1):
 *
 *  - #2938: a key typed in lower case is the same key, at every lookup, and an
 *    old imported key with lower-case letters still answers to itself;
 *  - #2917: a key granted to an address typed with capitals is stored in lower
 *    case, and a row stored with capitals before that is found, and left as is.
 *
 * Every key is minted by the real generator at runtime; none is a real key.
 */
import assert from "node:assert/strict";
import { after, before, beforeEach, describe, test } from "node:test";

import { eq, sql } from "drizzle-orm";
import { NextRequest } from "next/server";

import {
  db,
  loadDbLayer,
  resetDatabase,
  seedUser,
} from "./credit-ledger-harness";
import { consoleSilencer, moduleMock, moduleUrl } from "./module-mock";
import { USE_D1 } from "../src/db/backend";
import * as schema from "../src/db/schema";

process.env.SKIP_ENV_VALIDATION = "1";

const EMAIL = "u1@example.test";
const TYPED = "U1@Example.TEST";
let session: { user: object; session: object } | null = null;

moduleMock.module(moduleUrl("../src/lib/auth.ts"), {
  namedExports: { auth: { api: { getSession: async () => session } } },
});
moduleMock.module(moduleUrl("../lib/clients/stripe.ts"), {
  namedExports: { stripe: {}, stripeRefundApi: {} },
});

type Post = (request: NextRequest) => Promise<Response>;

let L: Awaited<ReturnType<typeof loadDbLayer>>;
let newKey: () => string;
let validate: Post;
let activate: Post;
let profile: Post;
const logging = consoleSilencer(["log", "warn", "error"], []);

before(async () => {
  L = await loadDbLayer();
  newKey = (await import("../lib/services/license-key")).generateLicenseKey;
  ({ POST: validate } = await import("../app/api/license/validate/route"));
  ({ POST: activate } = await import("../app/api/license/activate/route"));
  ({ GET: profile } = await import("../app/api/customer/profile/route"));
});

beforeEach(async () => {
  await resetDatabase();
  await seedUser("u1");
  session = null;
  logging.silence();
});

after(() => logging.restore());

const post = async (handler: Post, body: object) => {
  const response = await handler(
    new NextRequest("https://hyperwhisper.test/api/license", {
      method: "POST",
      body: JSON.stringify(body),
    }),
  );

  return {
    status: response.status,
    body: (await response.json()) as Record<string, unknown>,
  };
};

async function insert(key: string, email = EMAIL, userId = "u1") {
  const row = await L.insertAccountKey({ key, email, userId });

  assert.ok(row);

  return row;
}

/** A row as `insertAccountKey` wrote it before #2917: the address as typed. */
async function insertAsTyped(key: string, email = TYPED) {
  const row = await insert(key);

  await db
    .update(schema.accountKeys)
    .set({ email })
    .where(eq(schema.accountKeys.id, row.id));

  return row;
}

const emailOf = async (id: string) =>
  (await db.select().from(schema.accountKeys).where(eq(schema.accountKeys.id, id)))[0]
    .email;

describe("a key typed in lower case (#2938)", () => {
  test("activates and validates, and only the cloud is told the spelling differs", async () => {
    const key = newKey();
    const typed = key.toLowerCase();

    await insert(key);

    const activated = await post(activate, { license_key: typed });
    assert.equal(activated.status, 200);
    assert.equal(activated.body.valid, true);

    assert.deepEqual(await post(validate, { license_key: typed }), {
      status: 200,
      body: { valid: true },
    });
    const forCloud = { include_credits: true };
    const lower = await post(validate, { license_key: ` ${typed} `, ...forCloud });
    const upper = await post(validate, { license_key: ` ${key} `, ...forCloud });
    assert.equal(lower.body.matched_upper_case, true);
    assert.ok(!("matched_upper_case" in upper.body));
  });

  test("finds the row under a share lock, in a grant and in the device search", async () => {
    const key = newKey();
    const row = await insert(key);
    const typed = key.toLowerCase();

    if (!USE_D1) {
      await db.transaction(async (tx) => {
        const locked = await L.findAccountByKey(typed, tx as never, {
          lockForShare: true,
        });
        assert.equal(locked?.id, row.id);
      });
    }
    const granted = await L.grantCreditLotToGrantedKey(
      { key: typed },
      { amount: 5, sourceType: "admin_manual", sourceId: "typed" },
    );
    assert.equal(granted.status, "processed");

    await L.upsertDeviceValidation(row.id, "device-1");
    const found = await L.getDeviceCountsPerLicense(undefined, { search: typed });
    assert.deepEqual(found.rows.map((r) => r.licenseKeyId), [row.id]);
  });

  test("a revoked or unknown key is refused in either case", async () => {
    const key = newKey();
    const row = await insert(key);

    await L.revokeAccountKey(row.id, "u1");
    for (const license_key of [key, key.toLowerCase()]) {
      const reply = await post(validate, { license_key });
      assert.equal(reply.status, 400);
      assert.equal(reply.body.error, "License is revoked");
    }
    assert.equal(await L.findAccountByKey(newKey().toLowerCase()), null);
  });

  test("an imported key keeps its own letters: exact first, then upper case", async () => {
    const mixed = await insert("Legacy-ab12");
    const upper = await insert("LEGACY-AB12");

    assert.equal((await L.findAccountByKey("Legacy-ab12"))?.id, mixed.id);
    assert.equal((await L.findAccountByKey("LEGACY-AB12"))?.id, upper.id);
    assert.equal((await L.findAccountByKey("legacy-ab12"))?.id, upper.id);

    await db.delete(schema.accountKeys).where(eq(schema.accountKeys.id, upper.id));
    assert.equal((await L.findAccountByKey("Legacy-ab12"))?.id, mixed.id);
    assert.equal(await L.findAccountByKey("LEGACY-AB12"), null);
  });

  test("the old string of a rotated key stays dead in either case", async () => {
    const key = newKey();
    const row = await insert(key);
    const rotated = await L.rotateAccountKey({
      id: row.id,
      userId: "u1",
      email: EMAIL,
      expectedKey: key,
    });

    assert.equal(rotated.status, "rotated");
    assert.equal(await L.findAccountByKey(key.toLowerCase()), null);
  });
});

describe("a key granted to an address typed with capitals (#2917)", () => {
  test("is stored in lower case from now on", async () => {
    const row = await insert(newKey(), ` ${TYPED} `);

    assert.equal(row.email, EMAIL);
    assert.equal(await emailOf(row.id), EMAIL);
  });

  test("an older row shows for its owner, and its stored address does not change", async () => {
    const old = await insertAsTyped(newKey());
    const current = await insert(newKey());

    for (const asked of [EMAIL, TYPED]) {
      const ids = (await L.getAccountKeysByEmail(asked)).map((row) => row.id);
      assert.deepEqual(ids.sort(), [old.id, current.id].sort());
    }
    session = {
      user: { id: "u1", email: EMAIL },
      session: { id: "s1", signInMethod: "email" },
    };
    const page = (await (
      await profile(new NextRequest("https://hyperwhisper.test/api/customer/profile"))
    ).json()) as { licenses: Array<{ id: string }> };
    assert.deepEqual(page.licenses.map((l) => l.id).sort(), [old.id, current.id].sort());
    assert.deepEqual(await L.getGrantedEmails(), [EMAIL]);
    assert.equal(await emailOf(old.id), TYPED);
  });

  test("another person's rows are never returned", async () => {
    await seedUser("u2");
    await insertAsTyped(newKey());
    await insert(newKey(), "u2@example.test", "u2");
    // A row of the same user under a different address is not this address's.
    await insertAsTyped(newKey(), "Someone.Else@example.test");

    assert.equal((await L.getAccountKeysByEmail(EMAIL)).length, 1);
    assert.equal((await L.getAccountKeysByEmail("u2@example.test")).length, 1);
    assert.equal((await L.getAccountKeysByEmail("nobody@example.test")).length, 0);
  });

  test("its owner can replace it, add one beside it and delete it", async () => {
    const key = newKey();
    const old = await insertAsTyped(key);
    const owner = { id: old.id, userId: "u1", email: EMAIL };

    const last = await L.deleteAccountKey({ ...owner, expectedKey: key });
    assert.equal(last.status, "last_key");

    const issued = await L.issueAccountKey({ userId: "u1", email: EMAIL });
    assert.equal(issued.status, "issued");

    const rotated = await L.rotateAccountKey({ ...owner, expectedKey: key });
    assert.ok(rotated.status === "rotated");
    assert.equal(await emailOf(old.id), TYPED);

    const deleted = await L.deleteAccountKey({
      ...owner,
      expectedKey: rotated.license.key,
    });
    assert.equal(deleted.status, "deleted");

    const stranger = await L.rotateAccountKey({
      ...owner,
      email: "u2@example.test",
      expectedKey: rotated.license.key,
    });
    assert.equal(stranger.status, "not_found");
  });

  test("the live-key cap counts the older row", async () => {
    await insertAsTyped(newKey());
    const { MAX_LIVE_ACCOUNT_KEYS } = await import("../lib/account-key-limits");
    for (let n = 1; n < MAX_LIVE_ACCOUNT_KEYS; n++) await insert(newKey());

    assert.equal(
      (await L.issueAccountKey({ userId: "u1", email: EMAIL })).status,
      "cap_reached",
    );
  });

  test("on D1, finding it reads two indexes and scans no table", { skip: !USE_D1 }, async () => {
    await insertAsTyped(newKey());
    const client = (db as unknown as { $client: { prepare(q: string): unknown } }).$client;
    const real = client.prepare;
    let text = "";
    client.prepare = (query) => {
      text = query;

      return real.call(client, query);
    };
    try {
      await L.getAccountKeysByEmail(EMAIL);
    } finally {
      client.prepare = real;
    }
    const parts = text.split("?");
    const bound = sql.join(
      parts.flatMap((part, i) => (i === 0 ? [sql.raw(part)] : [sql`${EMAIL}`, sql.raw(part)])),
    );
    const plan = (await db.execute(sql`EXPLAIN QUERY PLAN ${bound}`)) as unknown as {
      rows: Array<{ detail: string }>;
    };
    const steps = plan.rows.map((row) => row.detail);

    assert.ok(steps.some((s) => s.includes("idx_account_keys_email")), steps.join("\n"));
    assert.ok(steps.some((s) => s.includes("idx_account_keys_user_id")), steps.join("\n"));
    assert.ok(!steps.some((s) => s.startsWith("SCAN")), steps.join("\n"));
  });
});
