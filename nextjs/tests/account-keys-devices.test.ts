/**
 * The Account Key and device queries in `src/lib/db-layer.ts`, run against a
 * real Postgres (PGlite, see `credit-ledger-harness.ts`) with the real
 * migrations.
 *
 * These rows are the licence: `findAccountByKey` decides whether a desktop
 * app is entitled, `revokeAccountKey` takes that away (and must sign the
 * holder out of the web portal in the same transaction), and the device rows
 * are what the admin reads to spot one key shared across many machines.
 */
import { before, beforeEach, describe, test } from "node:test";
import assert from "node:assert/strict";

import { sql } from "drizzle-orm";

import { insertInPieces, refuseSessionDeletes, db, loadDbLayer, resetDatabase, seedUser } from "./credit-ledger-harness";
import { accountKeyColumns } from "../src/lib/account-key-fingerprint";
import * as schema from "../src/db/schema";

const DAY = 24 * 60 * 60 * 1000;
const daysAgo = (n: number) => new Date(Date.now() - n * DAY);

let L: Awaited<ReturnType<typeof loadDbLayer>>;

before(async () => {
  L = await loadDbLayer();
});

beforeEach(async () => {
  await resetDatabase();
  await db.execute(sql`TRUNCATE device_validations`);
});

async function seedSession(id: string, userId: string): Promise<void> {
  await db.insert(schema.session).values({
    id,
    token: `token-${id}`,
    userId,
    expiresAt: new Date(Date.now() + 90 * DAY),
  });
}

async function sessionIds(): Promise<string[]> {
  const rows = await db.select({ id: schema.session.id }).from(schema.session);
  return rows.map((r) => r.id).sort();
}

async function seedKey(
  key: string,
  userId: string,
  extra: { email?: string; status?: string; stripeSessionId?: string; createdAt?: Date } = {},
): Promise<string> {
  const [row] = await db
    .insert(schema.accountKeys)
    .values({
      ...accountKeyColumns(key),
      userId,
      email: extra.email ?? `${userId}@example.test`,
      status: extra.status ?? "granted",
      stripeSessionId: extra.stripeSessionId ?? null,
      ...(extra.createdAt ? { createdAt: extra.createdAt } : {}),
    })
    .returning({ id: schema.accountKeys.id });
  return row.id;
}

async function keyRow(id: string) {
  const row = await db.query.accountKeys.findFirst({ where: (t, { eq }) => eq(t.id, id) });
  assert.ok(row, `no account key ${id}`);
  return row;
}

async function seedDevice(
  licenseKeyId: string,
  deviceId: string,
  lastValidatedAt: Date,
  deviceName: string | null = null,
): Promise<void> {
  await db.insert(schema.deviceValidations).values({
    licenseKeyId,
    deviceId,
    deviceName,
    // Seed createdAt from the test clock too. The column default is the
    // database's now(), which can land in the same millisecond as (or after)
    // a later JS `new Date()`, so a strict ordering check flaked (#1174).
    createdAt: lastValidatedAt,
    lastValidatedAt,
  });
}

describe("insertAccountKey", () => {
  test("a key with no status is stored as granted, with null Stripe ids", async () => {
    await seedUser("u1");

    const row = await L.insertAccountKey({ key: "HW-AAAA", email: "u1@example.test", userId: "u1" });

    assert.ok(row);
    assert.equal(row.key, "HW-AAAA");
    assert.equal(row.email, "u1@example.test");
    assert.equal(row.userId, "u1");
    assert.equal(row.status, "granted");
    assert.equal(row.stripeCustomerId, null);
    assert.equal(row.stripeSessionId, null);
    assert.equal(row.polarLicenseKeyId, null);
    assert.ok(row.createdAt instanceof Date);
    const stored = await keyRow(row.id);
    assert.equal(stored.status, "granted");
  });

  test("an explicit status and Stripe ids are stored as given", async () => {
    await seedUser("u1");

    const row = await L.insertAccountKey({
      key: "HW-BBBB",
      email: "u1@example.test",
      userId: "u1",
      status: "revoked",
      stripeCustomerId: "cus_1",
      stripeSessionId: "cs_1",
    });

    assert.ok(row);
    const stored = await keyRow(row.id);
    assert.equal(stored.status, "revoked");
    assert.equal(stored.stripeCustomerId, "cus_1");
    assert.equal(stored.stripeSessionId, "cs_1");
  });
});

describe("updateAccountKey", () => {
  test("changes only the fields it is given", async () => {
    await seedUser("u1");
    const id = await seedKey("HW-CCCC", "u1", { email: "old@example.test" });

    await L.updateAccountKey(id, { stripeCustomerId: "cus_9" });

    let row = await keyRow(id);
    assert.equal(row.stripeCustomerId, "cus_9");
    assert.equal(row.status, "granted");
    assert.equal(row.email, "old@example.test");

    await L.updateAccountKey(id, { status: "revoked", email: "new@example.test" });

    row = await keyRow(id);
    assert.equal(row.status, "revoked");
    assert.equal(row.email, "new@example.test");
    assert.equal(row.stripeCustomerId, "cus_9");
  });

  test("an explicit null clears the Stripe customer", async () => {
    await seedUser("u1");
    const id = await seedKey("HW-DDDD", "u1");
    await L.updateAccountKey(id, { stripeCustomerId: "cus_9" });

    await L.updateAccountKey(id, { stripeCustomerId: null });

    assert.equal((await keyRow(id)).stripeCustomerId, null);
  });

  test("touches no other key", async () => {
    await seedUser("u1");
    const a = await seedKey("HW-EEEE", "u1");
    const b = await seedKey("HW-FFFF", "u1");

    await L.updateAccountKey(a, { status: "revoked" });

    assert.equal((await keyRow(a)).status, "revoked");
    assert.equal((await keyRow(b)).status, "granted");
  });
});

describe("revokeAccountKey", () => {
  test("returns the key held at revocation, and no key for an owner-deleted row", async () => {
    await seedUser("owner");
    const id = await seedKey("before", "owner");
    const deleted = await seedKey("removed", "owner", { status: "deleted" });
    const rotation = await L.rotateAccountKey({
      id, userId: "owner", email: "owner@example.test", expectedKey: "before",
    });
    assert.equal(rotation.status, "rotated");

    assert.deepEqual(await L.revokeAccountKey(id, "owner"), {
      revoked: true,
      revokedKey: rotation.license.key,
    });
    assert.deepEqual(await L.revokeAccountKey(deleted, "owner"), { revoked: false });
  });

  test("revokes the key and deletes every session of its owner, and only theirs", async () => {
    await seedUser("owner");
    await seedUser("other");
    const id = await seedKey("HW-REV1", "owner");
    const kept = await seedKey("HW-REV2", "owner");
    await seedSession("s-owner-1", "owner");
    await seedSession("s-owner-2", "owner");
    await seedSession("s-other", "other");

    await L.revokeAccountKey(id, "owner");

    assert.equal((await keyRow(id)).status, "revoked");
    assert.equal((await keyRow(kept)).status, "granted");
    assert.deepEqual(await sessionIds(), ["s-other"]);
  });

  test("an admin revoking a key on their own account keeps their session", async () => {
    await seedUser("admin");
    const id = await seedKey("HW-REV3", "admin");
    await seedSession("s-admin", "admin");

    await L.revokeAccountKey(id, "admin", { actingUserId: "admin" });

    assert.equal((await keyRow(id)).status, "revoked");
    assert.deepEqual(await sessionIds(), ["s-admin"]);
  });

  test("an admin revoking someone else's key still signs that user out", async () => {
    await seedUser("admin");
    await seedUser("owner");
    const id = await seedKey("HW-REV4", "owner");
    await seedSession("s-admin", "admin");
    await seedSession("s-owner", "owner");

    await L.revokeAccountKey(id, "owner", { actingUserId: "admin" });

    assert.equal((await keyRow(id)).status, "revoked");
    assert.deepEqual(await sessionIds(), ["s-admin"]);
  });

  test("a failed session delete rolls the status write back", async () => {
    await seedUser("owner");
    const id = await seedKey("HW-REV5", "owner");
    await seedSession("s-owner", "owner");
    const allowDeletes = await refuseSessionDeletes();

    try {
      await assert.rejects(L.revokeAccountKey(id, "owner"), (err: Error) => {
        // Drizzle wraps the Postgres error; the trigger's message is the cause.
        assert.match(String((err.cause as Error | undefined)?.message), /session delete refused/);
        return true;
      });
      assert.equal((await keyRow(id)).status, "granted");
      assert.deepEqual(await sessionIds(), ["s-owner"]);
    } finally {
      await allowDeletes();
    }
  });
});

describe("revokeWebAccess", () => {
  test("deletes the user's sessions outside a transaction too", async () => {
    await seedUser("u1");
    await seedUser("u2");
    await seedSession("a", "u1");
    await seedSession("b", "u2");

    await L.revokeWebAccess("u1");

    assert.deepEqual(await sessionIds(), ["b"]);
  });

  test("keepSessionId spares only the named session of the target user", async () => {
    await seedUser("u1");
    await seedUser("u2");
    await seedSession("current", "u1");
    await seedSession("old", "u1");
    await seedSession("other", "u2");

    await L.revokeWebAccess("u1", { keepSessionId: "current" });

    assert.deepEqual(await sessionIds(), ["current", "other"]);
  });

  test("skips the sweep when the acting user is the user", async () => {
    await seedUser("u1");
    await seedSession("a", "u1");

    await L.revokeWebAccess("u1", { actingUserId: "u1" });

    assert.deepEqual(await sessionIds(), ["a"]);
  });
});

describe("Account Key lookups", () => {
  test("findAccountByKey trims the key and returns null for an unknown key", async () => {
    await seedUser("u1");
    const id = await seedKey("HW-LOOK", "u1");

    const found = await L.findAccountByKey("  HW-LOOK \n");
    assert.equal(found?.id, id);
    assert.equal(found?.userId, "u1");
    assert.equal(await L.findAccountByKey("HW-NOPE"), null);
    // Typed in lower case it is the same key (#2938).
    assert.equal((await L.findAccountByKey("hw-look"))?.id, id);
    // Only try the upper-case spelling as a fallback. An imported lower-case
    // key cannot be claimed by typing a different spelling.
    await seedKey("hw-import", "u1");
    assert.equal(await L.findAccountByKey("HW-IMPORT"), null);
  });

  test("findAccountById returns the row, or null", async () => {
    await seedUser("u1");
    const id = await seedKey("HW-BYID", "u1");

    assert.equal((await L.findAccountById(id))?.key, "HW-BYID");
    assert.equal(await L.findAccountById("00000000-0000-0000-0000-000000000000"), null);
  });

  test("findAccountByStripeSession matches the session id exactly", async () => {
    await seedUser("u1");
    const id = await seedKey("HW-SESS", "u1", { stripeSessionId: "cs_test_1" });
    await seedKey("HW-SESS2", "u1", { stripeSessionId: "cs_test_2" });

    assert.equal((await L.findAccountByStripeSession("cs_test_1"))?.id, id);
    assert.equal(await L.findAccountByStripeSession("cs_test_3"), null);
  });

  test("getAccountKeysByEmail lowercases the input and lists the newest key first", async () => {
    await seedUser("u1");
    await seedUser("u2");
    await seedKey("HW-OLD", "u1", { email: "same@example.test", createdAt: daysAgo(10) });
    await seedKey("HW-NEW", "u1", { email: "same@example.test", createdAt: daysAgo(1) });
    await seedKey("HW-MID", "u1", { email: "same@example.test", createdAt: daysAgo(5) });
    await seedKey("HW-ELSE", "u2", { email: "else@example.test" });

    const rows = await L.getAccountKeysByEmail("Same@Example.TEST");

    assert.deepEqual(
      rows.map((r) => r.key),
      ["HW-NEW", "HW-MID", "HW-OLD"],
    );
    assert.deepEqual(await L.getAccountKeysByEmail("nobody@example.test"), []);
  });
});

describe("upsertDeviceValidation", () => {
  test("a validation that read the old key cannot put a device back after rotation", async () => {
    await seedUser("owner");
    const id = await seedKey("before", "owner");
    await seedDevice(id, "device", daysAgo(1));

    // Pause validation after its lookup and let rotation commit before tracking.
    const old = await L.findAccountByKey("before");
    assert.ok(old);
    const rotation = await L.rotateAccountKey({
      id, userId: old.userId, email: old.email, expectedKey: old.key,
    });
    assert.equal(rotation.status, "rotated");
    assert.equal(rotation.devicesCleared, 1);

    await L.upsertDeviceValidation(old, "device", "Old");
    assert.equal((await L.getDevicesForLicense(id)).total, 0);

    await L.upsertDeviceValidation(rotation.license, "device", "New");
    await L.upsertDeviceValidation(old, "device", "Old");
    const { devices } = await L.getDevicesForLicense(id);
    assert.deepEqual(devices.map((row) => row.deviceName), ["New"]);
  });

  test("a new device is stored once; a repeat updates its name and time", async () => {
    await seedUser("u1");
    const lic = await keyRow(await seedKey("HW-DEV1", "u1"));
    const seededAt = daysAgo(3);
    await seedDevice(lic.id, "dev-1", seededAt, "Old name");

    const before = Date.now();
    await L.upsertDeviceValidation(lic, "dev-1", "New name");
    await L.upsertDeviceValidation(lic, "dev-2");

    const rows = await db
      .select()
      .from(schema.deviceValidations)
      .orderBy(schema.deviceValidations.deviceId);
    assert.equal(rows.length, 2);
    assert.equal(rows[0].deviceId, "dev-1");
    assert.equal(rows[0].deviceName, "New name");
    assert.ok(rows[0].lastValidatedAt.getTime() >= before - 1000);
    assert.equal(rows[0].createdAt.getTime(), seededAt.getTime());
    assert.ok(rows[0].createdAt.getTime() < rows[0].lastValidatedAt.getTime());
    assert.equal(rows[1].deviceId, "dev-2");
    assert.equal(rows[1].deviceName, null);
  });

  test("a repeat with no name clears the stored name", async () => {
    await seedUser("u1");
    const lic = await keyRow(await seedKey("HW-DEV2", "u1"));
    await L.upsertDeviceValidation(lic, "dev-1", "Laptop");

    await L.upsertDeviceValidation(lic, "dev-1", "");

    const rows = await db.select().from(schema.deviceValidations);
    assert.equal(rows.length, 1);
    assert.equal(rows[0].deviceName, null);
  });

  test("the same device id on two keys is two rows", async () => {
    await seedUser("u1");
    const a = await keyRow(await seedKey("HW-DEV3", "u1"));
    const b = await keyRow(await seedKey("HW-DEV4", "u1"));

    await L.upsertDeviceValidation(a, "dev-1", "A");
    await L.upsertDeviceValidation(b, "dev-1", "B");

    const rows = await db.select().from(schema.deviceValidations);
    assert.equal(rows.length, 2);
  });
});

describe("getDevicesForLicense", () => {
  test("lists only that key's devices, most recently validated first", async () => {
    await seedUser("u1");
    const lic = await seedKey("HW-DL1", "u1");
    const other = await seedKey("HW-DL2", "u1");
    await seedDevice(lic, "old", daysAgo(40), "Old");
    await seedDevice(lic, "new", daysAgo(1), "New");
    await seedDevice(lic, "mid", daysAgo(10));
    await seedDevice(other, "foreign", daysAgo(0));

    const { devices: rows, total } = await L.getDevicesForLicense(lic);

    assert.equal(total, 3);
    assert.deepEqual(
      rows.map((r) => [r.deviceId, r.deviceName]),
      [
        ["new", "New"],
        ["mid", null],
        ["old", "Old"],
      ],
    );
    assert.ok(rows[0].lastValidatedAt instanceof Date);
    assert.ok(rows[0].createdAt instanceof Date);
  });

  test("sinceDays drops devices last validated before the window", async () => {
    await seedUser("u1");
    const lic = await seedKey("HW-DL3", "u1");
    await seedDevice(lic, "old", daysAgo(40));
    await seedDevice(lic, "edge", daysAgo(29));
    await seedDevice(lic, "new", daysAgo(1));

    const { devices: rows, total } = await L.getDevicesForLicense(lic, 30);

    assert.equal(total, 2);
    assert.deepEqual(
      rows.map((r) => r.deviceId),
      ["new", "edge"],
    );
  });
});

describe("getDevicesForLicense paging and search (#1661)", () => {
  // 120 devices, one per minute, so the order is known: dev-000 is newest.
  async function seedMany(lic: string, n: number): Promise<void> {
    const now = Date.now();
    await insertInPieces(
      Array.from({ length: n }, (_, i) => {
        const at = new Date(now - i * 60_000);
        return {
          licenseKeyId: lic,
          deviceId: `dev-${String(i).padStart(3, "0")}`,
          deviceName: `Mac ${i}`,
          createdAt: at,
          lastValidatedAt: at,
        };
      }),
      (rows) => db.insert(schema.deviceValidations).values(rows),
    );
  }

  test("returns 50 rows by default and the full total", async () => {
    await seedUser("u1");
    const lic = await seedKey("HW-PG1", "u1");
    await seedMany(lic, 120);

    const { devices, total } = await L.getDevicesForLicense(lic);

    assert.equal(L.DEVICES_PAGE_SIZE, 50);
    assert.equal(devices.length, 50);
    assert.equal(total, 120);
    assert.equal(devices[0].deviceId, "dev-000");
    assert.equal(devices[49].deviceId, "dev-049");
  });

  test("limit and offset walk the list with no gap and no repeat", async () => {
    await seedUser("u1");
    const lic = await seedKey("HW-PG2", "u1");
    await seedMany(lic, 120);

    const seen: string[] = [];
    for (let offset = 0; offset < 120; offset += 50) {
      const page = await L.getDevicesForLicense(lic, undefined, { limit: 50, offset });
      assert.equal(page.total, 120);
      seen.push(...page.devices.map((d) => d.deviceId));
    }

    assert.equal(seen.length, 120);
    assert.equal(new Set(seen).size, 120);
    assert.equal(seen[50], "dev-050");
    assert.equal(seen[119], "dev-119");
  });

  test("tied timestamps page in device id order", async () => {
    await seedUser("u1");
    const lic = await seedKey("HW-PG3", "u1");
    const at = daysAgo(1);
    for (const id of ["c", "a", "d", "b"]) await seedDevice(lic, id, at);

    const first = await L.getDevicesForLicense(lic, undefined, { limit: 2, offset: 0 });
    const second = await L.getDevicesForLicense(lic, undefined, { limit: 2, offset: 2 });

    assert.deepEqual(
      [...first.devices, ...second.devices].map((d) => d.deviceId),
      ["a", "b", "c", "d"],
    );
  });

  test("search matches the name or the id, case-insensitive, and counts only matches", async () => {
    await seedUser("u1");
    const lic = await seedKey("HW-PG4", "u1");
    const other = await seedKey("HW-PG5", "u1");
    await seedDevice(lic, "abc-111", daysAgo(1), "Studio MacBook");
    await seedDevice(lic, "xyz-studio", daysAgo(2), null);
    await seedDevice(lic, "def-222", daysAgo(3), "Office PC");
    await seedDevice(other, "studio-elsewhere", daysAgo(0), "Studio");

    const { devices, total } = await L.getDevicesForLicense(lic, undefined, {
      search: "  STUDIO ",
    });

    assert.equal(total, 2);
    assert.deepEqual(
      devices.map((d) => d.deviceId),
      ["abc-111", "xyz-studio"],
    );
  });

  test("LIKE wildcards in the search match only themselves", async () => {
    await seedUser("u1");
    const lic = await seedKey("HW-PG6", "u1");
    await seedDevice(lic, "plain", daysAgo(1), "Plain Mac");
    await seedDevice(lic, "pct", daysAgo(2), "100% Mac");
    await seedDevice(lic, "under_score", daysAgo(3), null);
    await seedDevice(lic, "back", daysAgo(4), "C:\\Mac");

    const pct = await L.getDevicesForLicense(lic, undefined, { search: "%" });
    const under = await L.getDevicesForLicense(lic, undefined, { search: "_" });
    const slash = await L.getDevicesForLicense(lic, undefined, { search: "\\" });

    assert.deepEqual(pct.devices.map((d) => d.deviceId), ["pct"]);
    assert.equal(pct.total, 1);
    assert.deepEqual(under.devices.map((d) => d.deviceId), ["under_score"]);
    assert.deepEqual(slash.devices.map((d) => d.deviceId), ["back"]);
  });

  test("search and the window combine, and a page past the end is empty with the total", async () => {
    await seedUser("u1");
    const lic = await seedKey("HW-PG7", "u1");
    await seedDevice(lic, "mac-old", daysAgo(40), "Mac");
    await seedDevice(lic, "mac-new", daysAgo(1), "Mac");

    const inWindow = await L.getDevicesForLicense(lic, 30, { search: "mac" });
    const past = await L.getDevicesForLicense(lic, undefined, { offset: 50 });

    assert.deepEqual(inWindow.devices.map((d) => d.deviceId), ["mac-new"]);
    assert.equal(inWindow.total, 1);
    assert.deepEqual(past.devices, []);
    assert.equal(past.total, 2);
  });
});

describe("escapeLikePattern", () => {
  test("escapes the three LIKE metacharacters and nothing else", () => {
    assert.equal(L.escapeLikePattern("a%b_c\\d"), "a\\%b\\_c\\\\d");
    assert.equal(L.escapeLikePattern("Ray's Mac"), "Ray's Mac");
  });
});

describe("getAccountKeyCustomerPage search (#1949)", () => {
  test("LIKE wildcards in the email search match only themselves", async () => {
    for (const u of ["plain", "pct", "under", "back"]) await seedUser(u);
    await seedKey("HW-CS1", "plain", { email: "axb@example.test" });
    await seedKey("HW-CS2", "pct", { email: "100%club@example.test" });
    await seedKey("HW-CS3", "under", { email: "a_b@example.test" });
    await seedKey("HW-CS4", "back", { email: "c\\d@example.test" });

    const find = (search: string) =>
      L.getAccountKeyCustomerPage({ search, page: 1, pageSize: 50 });

    const pct = await find("%");
    const under = await find("_");
    const aUnderB = await find("a_b");
    const slash = await find("\\");

    assert.deepEqual(pct.userIds, ["pct"]);
    assert.equal(pct.totalCustomers, 1);
    assert.deepEqual(under.userIds, ["under"]);
    assert.equal(under.totalCustomers, 1);
    assert.deepEqual(aUnderB.userIds, ["under"]);
    assert.deepEqual(slash.userIds, ["back"]);
  });

  test("a plain search still matches part of the email, case-insensitive", async () => {
    await seedUser("u1");
    await seedUser("u2");
    await seedKey("HW-CS5", "u1", { email: "Ray@Example.test" });
    await seedKey("HW-CS6", "u2", { email: "other@elsewhere.test" });

    const res = await L.getAccountKeyCustomerPage({ search: "ray@ex", page: 1, pageSize: 50 });

    assert.deepEqual(res.userIds, ["u1"]);
    assert.equal(res.totalCustomers, 1);
  });
});

describe("getDeviceCountsPerLicense", () => {
  test("counts devices per key, biggest first, as numbers, and skips keys with none", async () => {
    await seedUser("u1");
    await seedUser("u2");
    const one = await seedKey("HW-C1", "u1", { email: "one@example.test" });
    const three = await seedKey("HW-C3", "u2", { email: "three@example.test" });
    await seedKey("HW-C0", "u2");
    await seedDevice(one, "d1", daysAgo(1));
    await seedDevice(three, "d1", daysAgo(1));
    await seedDevice(three, "d2", daysAgo(2));
    await seedDevice(three, "d3", daysAgo(50));

    const { rows, total } = await L.getDeviceCountsPerLicense();

    assert.equal(total, 2);
    assert.deepEqual(rows, [
      { licenseKeyId: three, email: "three@example.test", licenseKey: "H…", deviceCount: 3 },
      { licenseKeyId: one, email: "one@example.test", licenseKey: "H…", deviceCount: 1 },
    ]);
    assert.equal(typeof rows[0].deviceCount, "number");
  });

  test("the email is lower case, as on the Customers page (#1660)", async () => {
    await seedUser("u1");
    const key = await seedKey("HW-CASE", "u1", {
      email: "First.Last+Invoices@Example.test",
    });
    await seedDevice(key, "d1", daysAgo(1));

    const { rows } = await L.getDeviceCountsPerLicense(30);

    assert.deepEqual(rows.map((r) => r.email), [
      "first.last+invoices@example.test",
    ]);
  });

  test("sinceDays counts only devices validated inside the window", async () => {
    await seedUser("u1");
    const a = await seedKey("HW-W1", "u1");
    const b = await seedKey("HW-W2", "u1");
    await seedDevice(a, "d1", daysAgo(1));
    await seedDevice(a, "d2", daysAgo(2));
    await seedDevice(b, "d1", daysAgo(3));
    await seedDevice(b, "d2", daysAgo(60));
    await seedDevice(b, "d3", daysAgo(70));

    const { rows, total } = await L.getDeviceCountsPerLicense(30);

    assert.deepEqual(
      rows.map((r) => [r.licenseKeyId, r.deviceCount]),
      [
        [a, 2],
        [b, 1],
      ],
    );
    assert.equal(total, 2);
  });

  test("a key with no device inside the window is not counted in the total", async () => {
    await seedUser("u1");
    const a = await seedKey("HW-T1", "u1");
    const b = await seedKey("HW-T2", "u1");
    await seedDevice(a, "d1", daysAgo(1));
    await seedDevice(b, "d1", daysAgo(60));

    const { rows, total } = await L.getDeviceCountsPerLicense(30);

    assert.deepEqual(rows.map((r) => r.licenseKeyId), [a]);
    assert.equal(total, 1);
  });
});

describe("getDeviceCountsPerLicense paging and search (#1948)", () => {
  // n keys of one owner, key i holding (i % 3) + 1 devices, so counts tie.
  async function seedKeys(n: number): Promise<string[]> {
    await seedUser("u1");
    const keys = Array.from({ length: n }, (_, i) => ({
      id: crypto.randomUUID(),
      key: `HW-PAGE-${String(i).padStart(4, "0")}`,
      userId: "u1",
      email: `buyer${i}@example.test`,
      status: "granted",
    }));
    await insertInPieces(keys, (rows) =>
      db.insert(schema.accountKeys).values(rows),
    );
    const at = daysAgo(1);
    await insertInPieces(
      keys.flatMap((k, i) =>
        Array.from({ length: (i % 3) + 1 }, (_, d) => ({
          licenseKeyId: k.id,
          deviceId: `dev-${i}-${d}`,
          createdAt: at,
          lastValidatedAt: at,
        })),
      ),
      (rows) => db.insert(schema.deviceValidations).values(rows),
    );
    return keys.map((k) => k.id);
  }

  test("returns 50 keys by default and the full total", async () => {
    await seedKeys(120);

    const { rows, total } = await L.getDeviceCountsPerLicense(30);

    assert.equal(L.ACCOUNT_KEYS_PAGE_SIZE, 50);
    assert.equal(rows.length, 50);
    assert.equal(total, 120);
    // 40 keys hold 3 devices: the page starts with them, then the 2s.
    assert.deepEqual(
      rows.map((r) => r.deviceCount),
      [...Array(40).fill(3), ...Array(10).fill(2)],
    );
  });

  test("equal counts keep key id order, so pages never repeat or skip a key", async () => {
    const ids = await seedKeys(120);

    const seen: string[] = [];
    for (let offset = 0; offset < 120; offset += 50) {
      const page = await L.getDeviceCountsPerLicense(30, { limit: 50, offset });
      assert.equal(page.total, 120);
      seen.push(...page.rows.map((r) => r.licenseKeyId));
    }

    const countOf = (i: number) => (i % 3) + 1;
    const expected = ids
      .map((id, i) => ({ id, n: countOf(i) }))
      .sort((a, b) => b.n - a.n || (a.id < b.id ? -1 : a.id > b.id ? 1 : 0))
      .map((r) => r.id);
    assert.deepEqual(seen, expected);
  });

  test("search matches the email, the hint or the whole key", async () => {
    await seedUser("u1");
    const ray = await seedKey("HW-ALPHA-0000-0000-0001", "u1", { email: "Ray@Example.test" });
    const key = await seedKey("HW-BRAVO-0000-0000-0002", "u1", { email: "other@example.test" });
    const none = await seedKey("HW-CHARL-0000-0000-0003", "u1", { email: "third@example.test" });
    for (const k of [ray, key, none]) await seedDevice(k, "d1", daysAgo(1));

    const byEmail = await L.getDeviceCountsPerLicense(30, { search: "ray@EX" });
    assert.deepEqual(byEmail.rows.map((r) => r.licenseKeyId), [ray]);
    assert.equal(byEmail.total, 1);

    // The hint in any case, as the list shows it, and the whole key.
    for (const search of [" hw-brav ", "HW-BRAV…", "HW-BRAVO-0000-0000-0002"]) {
      const byKey = await L.getDeviceCountsPerLicense(30, { search });
      assert.deepEqual(byKey.rows.map((r) => r.licenseKeyId), [key], search);
      assert.equal(byKey.rows[0].licenseKey, "HW-BRAV…");
      assert.equal(byKey.total, 1);
    }

    // Past the hint a part of a key finds nothing: matching it would let a
    // reader of the list spell out the rest.
    for (const search of ["HW-BRAVO", "0000-0002"]) {
      assert.equal((await L.getDeviceCountsPerLicense(30, { search })).total, 0, search);
    }

    // A row with no fingerprint yet is still found by its whole key.
    await db.update(schema.accountKeys).set({ keyHash: null, keyHint: null });
    const old = await L.getDeviceCountsPerLicense(30, { search: "HW-BRAVO-0000-0000-0002" });
    assert.deepEqual(old.rows.map((r) => r.licenseKeyId), [key]);
  });

  test("% and _ in the search match themselves, not any text", async () => {
    await seedUser("u1");
    const pct = await seedKey("H%-100-0000-0000-0000", "u1", { email: "pct@example.test" });
    const under = await seedKey("HW-K1", "u1", { email: "first_last@example.test" });
    const plain = await seedKey("HW-K2", "u1", { email: "firstxlast@example.test" });
    for (const k of [pct, under, plain]) await seedDevice(k, "d1", daysAgo(1));

    const percent = await L.getDeviceCountsPerLicense(30, { search: "%" });
    assert.deepEqual(percent.rows.map((r) => r.licenseKeyId), [pct]);
    assert.equal(percent.total, 1);

    const underscore = await L.getDeviceCountsPerLicense(30, { search: "FIRST_" });
    assert.deepEqual(underscore.rows.map((r) => r.licenseKeyId), [under]);
    assert.equal(underscore.total, 1);
  });
});
