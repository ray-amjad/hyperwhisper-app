/**
 * Mutation proof for tests/account-keys-devices.test.ts.
 *
 * Each entry below does ONE exact string replace in the DB layer or dialect,
 * runs the one test file, then puts the source back. A mutant that still
 * PASSES means the tests are hollow there.
 *
 * This file is a tool, not a test. `npm test` globs `tests/*.test.ts`, so it
 * is never picked up by the suite.
 *
 *   node tests/mutate-account-keys-devices.mjs
 */
import { execFileSync } from "node:child_process";
import { readFileSync, writeFileSync } from "node:fs";

const TEST = "tests/account-keys-devices.test.ts";
const FILE = "src/lib/db-layer.ts";

const MUTANTS = [
  {
    name: "insert a key with no status as revoked",
    from: '      status: data.status ?? "granted",',
    to: '      status: data.status ?? "revoked",',
  },
  {
    name: "drop the Stripe session id on insert",
    from: "      stripeSessionId: data.stripeSessionId ?? null,\n    })\n    .returning();",
    to: "      stripeSessionId: null,\n    })\n    .returning();",
  },
  {
    name: "updateAccountKey ignores the status",
    from: "  if (updates.status !== undefined) values.status = updates.status;\n",
    to: "",
  },
  {
    name: "updateAccountKey treats null as no change",
    from: "  if (updates.stripeCustomerId !== undefined) values.stripeCustomerId",
    to: "  if (updates.stripeCustomerId != null) values.stripeCustomerId",
  },
  {
    name: "updateAccountKey ignores the email",
    from: "  if (updates.email !== undefined) values.email = normalizeEmail(updates.email);\n",
    to: "",
  },
  {
    name: "updateAccountKey updates every key",
    from: "  await db.update(accountKeys).set(values).where(eq(accountKeys.id, id));",
    to: "  await db.update(accountKeys).set(values);",
  },
  {
    name: "revokeWebAccess never skips the acting user",
    from: "  if (options.actingUserId === userId) return;",
    to: "",
  },
  {
    name: "revokeWebAccess always skips",
    from: "  if (options.actingUserId === userId) return;",
    to: "  return;",
  },
  {
    name: "revokeWebAccess deletes every session",
    from: "    .delete(session)\n    .where(\n      options.keepSessionId\n        ? and(eq(session.userId, userId), ne(session.id, options.keepSessionId))\n        : eq(session.userId, userId),\n    );",
    to: "    .delete(session);",
  },
  {
    name: "revokeWebAccess ignores keepSessionId",
    from: "and(eq(session.userId, userId), ne(session.id, options.keepSessionId))",
    to: "eq(session.userId, userId)",
  },
  {
    name: "revokeWebAccess ignores the transaction",
    from: "  const runner = options.tx ?? db;",
    to: "  const runner = db;",
  },
  {
    name: "revokeAccountKey writes no revoked status",
    from: '      .set({ status: "revoked" })\n      .where(\n        and(\n          eq(accountKeys.id, id),\n          ne(accountKeys.status, ACCOUNT_KEY_DELETED_STATUS),',
    to: '      .set({ status: "granted" })\n      .where(\n        and(\n          eq(accountKeys.id, id),\n          ne(accountKeys.status, ACCOUNT_KEY_DELETED_STATUS),',
  },
  {
    name: "revokeAccountKey revokes every key",
    from: '      .set({ status: "revoked" })\n      .where(\n        and(\n          eq(accountKeys.id, id),\n          ne(accountKeys.status, ACCOUNT_KEY_DELETED_STATUS),',
    to: '      .set({ status: "revoked" })\n      .where(\n        and(\n          ne(accountKeys.status, ACCOUNT_KEY_DELETED_STATUS),',
  },
  {
    name: "revokeAccountKey drops the acting user",
    from: "    if (updated.length === 0) return { revoked: false };\n\n    await revokeWebAccess(userId, { ...options, tx });",
    to: "    if (updated.length === 0) return { revoked: false };\n\n    await revokeWebAccess(userId, { tx });",
  },
  {
    name: "findAccountByKey does not trim",
    from: "  const typed = key.trim();",
    to: "  const typed = key;",
  },
  {
    name: "findAccountByKey matches case-insensitively",
    from: "    eq(accountKeys.key, wanted),",
    to: "    sql`lower(${accountKeys.key}) = lower(${wanted})`,",
  },
  {
    name: "findAccountById matches nothing",
    from: "    where: eq(accountKeys.id, id),\n  });\n  return row ? drizzleAccountKeyToRow(row) : null;",
    to: "    where: eq(accountKeys.id, sql`gen_random_uuid()`),\n  });\n  return row ? drizzleAccountKeyToRow(row) : null;",
  },
  {
    name: "findAccountByStripeSession ignores the session id",
    from: "    where: eq(accountKeys.stripeSessionId, sessionId),",
    to: "    where: undefined,",
  },
  {
    name: "getAccountKeysByEmail does not lowercase",
    from: "  const wanted = normalizeEmail(email);",
    to: "  const wanted = email.trim();",
  },
  {
    name: "getAccountKeysByEmail lists the oldest first",
    from: "        isEmail(accountKeys.email, wanted),\n      ),\n    ),\n    orderBy: [desc(accountKeys.createdAt)],",
    to: "        isEmail(accountKeys.email, wanted),\n      ),\n    ),\n    orderBy: [accountKeys.createdAt],",
  },
  {
    name: "a repeat validation keeps the old device name",
    from: "      set: {\n        deviceName: deviceName || null,\n        lastValidatedAt: new Date(),\n      },",
    to: "      set: {\n        lastValidatedAt: new Date(),\n      },",
  },
  {
    name: "a repeat validation keeps the old time",
    from: "      set: {\n        deviceName: deviceName || null,\n        lastValidatedAt: new Date(),\n      },",
    to: "      set: {\n        deviceName: deviceName || null,\n      },",
  },
  {
    name: "dedup a device on its id alone",
    from: "      target: [deviceValidations.licenseKeyId, deviceValidations.deviceId],",
    to: "      target: [deviceValidations.deviceId],",
  },
  {
    name: "getDevicesForLicense ignores the window",
    from: "  const conditions = [eq(deviceValidations.licenseKeyId, licenseKeyId)];\n  if (sinceDays) {",
    to: "  const conditions = [eq(deviceValidations.licenseKeyId, licenseKeyId)];\n  if (false) {",
  },
  {
    name: "getDevicesForLicense lists every key's devices",
    from: "  const conditions = [eq(deviceValidations.licenseKeyId, licenseKeyId)];",
    to: "  const conditions = [sql`true`];",
  },
  {
    name: "getDevicesForLicense lists the oldest first",
    from: "      .orderBy(\n        desc(deviceValidations.lastValidatedAt),\n        asc(deviceValidations.deviceId)\n      )",
    to: "      .orderBy(\n        deviceValidations.lastValidatedAt,\n        asc(deviceValidations.deviceId)\n      )",
  },
  {
    name: "getDevicesForLicense window is one day short",
    from: "    since.setDate(since.getDate() - sinceDays);\n    conditions.push(gte(deviceValidations.lastValidatedAt, since));\n  }\n  const search = page.search?.trim();",
    to: "    since.setDate(since.getDate() - sinceDays + 2);\n    conditions.push(gte(deviceValidations.lastValidatedAt, since));\n  }\n  const search = page.search?.trim();",
  },
  {
    name: "getDevicesForLicense reverses the device id tie-break",
    from: "asc(deviceValidations.deviceId)",
    to: "desc(deviceValidations.deviceId)",
  },
  {
    name: "getDevicesForLicense does not trim the search",
    from: "const search = page.search?.trim();",
    to: "const search = page.search;",
  },
  {
    name: "getDevicesForLicense ignores the device name",
    from: "containsText(deviceValidations.deviceName, search),",
    to: "",
  },
  {
    name: "getDevicesForLicense ignores the device id",
    from: "containsText(deviceValidations.deviceId, search)",
    to: "",
  },
  {
    name: "getDevicesForLicense searches case-sensitively",
    file: "src/db/dialect.ts",
    from: "  ilike,",
    to: "  like as ilike,",
  },
  {
    name: "getDevicesForLicense skips escapeLikePattern",
    file: "src/db/dialect.ts",
    from: "escapeLikePattern(text)",
    to: "text",
  },
  {
    name: "getDevicesForLicense ignores the requested limit",
    from: ".limit(page.limit ?? DEVICES_PAGE_SIZE)",
    to: ".limit(DEVICES_PAGE_SIZE)",
  },
  {
    name: "getDevicesForLicense ignores the offset",
    from: ".limit(page.limit ?? DEVICES_PAGE_SIZE)\n      .offset(page.offset ?? 0)",
    to: ".limit(page.limit ?? DEVICES_PAGE_SIZE)",
  },
  {
    name: "getDevicesForLicense counts only the current page",
    from: "return { devices, total: Number(countRows[0]?.total ?? 0) };",
    to: "return { devices, total: devices.length };",
  },
  {
    name: "getDeviceCountsPerLicense ignores the window",
    from: "  const conditions = [];\n  if (sinceDays) {",
    to: "  const conditions = [];\n  if (false) {",
  },
  {
    name: "getDeviceCountsPerLicense lists the smallest first",
    from: "      .orderBy(sql`count(${deviceValidations.id}) desc`, asc(accountKeys.id))",
    to: "      .orderBy(sql`count(${deviceValidations.id}) asc`, asc(accountKeys.id))",
  },
  {
    name: "getDeviceCountsPerLicense returns the raw count",
    from: "      deviceCount: Number(r.deviceCount),",
    to: "      deviceCount: String(r.deviceCount) as unknown as number,",
  },
  {
    name: "getDeviceCountsPerLicense keeps keys with no devices",
    from: "      .innerJoin(\n        accountKeys,\n        eq(deviceValidations.licenseKeyId, accountKeys.id),",
    to: "      .rightJoin(\n        accountKeys,\n        eq(deviceValidations.licenseKeyId, accountKeys.id),",
  },
];
const results = [];

for (const mutant of MUTANTS) {
  const file = mutant.file ?? FILE;
  const original = readFileSync(file, "utf8");
  const occurrences = original.split(mutant.from).length - 1;
  if (occurrences !== 1) {
    results.push({ ...mutant, verdict: `SKIPPED (${occurrences} matches)` });
    console.log(`SKIPPED (${occurrences})  ${mutant.name}`);
    continue;
  }

  writeFileSync(file, original.replace(mutant.from, mutant.to));

  let killed = false;
  try {
    execFileSync(
      "node",
      ["--import", "tsx", "--experimental-test-module-mocks", "--test", TEST],
      { stdio: "pipe" },
    );
  } catch {
    killed = true;
  } finally {
    writeFileSync(file, original);
  }

  const verdict = killed
    ? "KILLED"
    : mutant.equivalent
      ? "SURVIVED (equivalent)"
      : "SURVIVED";
  results.push({ ...mutant, verdict });
  console.log(`${verdict.padEnd(21)} ${mutant.name}`);
}

const survivors = results.filter(
  (r) => r.verdict !== "KILLED" && r.verdict !== "SURVIVED (equivalent)",
);
console.log("");
console.log(`| Mutation | Verdict |`);
console.log(`| --- | --- |`);
for (const r of results) console.log(`| ${r.name} | ${r.verdict} |`);
console.log("");
const killedCount = results.filter((r) => r.verdict === "KILLED").length;
console.log(
  `${killedCount}/${results.length} killed, ` +
    `${results.length - killedCount - survivors.length} equivalent, ` +
    `${survivors.length} hollow`,
);
process.exit(survivors.length === 0 ? 0 : 1);
