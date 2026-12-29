/**
 * Mutation proof for tests/license-read-routes.test.ts.
 *
 * Each entry below does ONE exact string replace in one of the two route
 * sources, runs the one test file, then puts the source back. A mutant that
 * still PASSES means the tests are hollow there.
 *
 * This file is a tool, not a test. `npm test` globs `tests/*.test.ts`, so it
 * is never picked up by the suite.
 *
 *   node tests/mutate-license-read-routes.mjs
 */
import { execFileSync } from "node:child_process";
import { readFileSync, writeFileSync } from "node:fs";

const TEST = "tests/license-read-routes.test.ts";

const EMAILS = "app/api/internal/granted-emails/route.ts";
const PROFILE = "app/api/customer/profile/route.ts";

const MUTANTS = [
  {
    file: EMAILS,
    name: "accept any x-internal-secret",
    from: "if (!timingSafeEqualSecret(secret, env.HYPERWHISPER_INTERNAL_SECRET)) {",
    to: "if (false) {",
  },
  {
    file: EMAILS,
    name: "answer 200 instead of 401 on a bad secret",
    from: 'return NextResponse.json({ error: "Unauthorized" }, { status: 401 });',
    to: 'return NextResponse.json({ error: "Unauthorized" }, { status: 200 });',
  },
  {
    file: EMAILS,
    name: "swallow a read fault and answer an empty list",
    from: "    const emails = await getGrantedEmails();",
    to: "    const emails = await getGrantedEmails().catch(() => []);",
  },
  {
    file: PROFILE,
    name: "serve the profile to a signed-out caller",
    from: "if (!session?.user) {",
    to: "if (false) {",
  },
  {
    file: PROFILE,
    name: "sum the credits per license, double-counting a pooled balance",
    from: "    const totalCredits = userIds.reduce(\n      (sum, uid) => sum + (creditMap.get(uid) || 0),\n      0\n    );",
    to: "    const totalCredits = licensesWithCredits.reduce(\n      (sum, l) => sum + l.credits,\n      0\n    );",
  },
  {
    file: PROFILE,
    name: "look the email up without lowercasing it",
    from: 'const userEmail = user.email?.toLowerCase() ?? "";',
    to: 'const userEmail = user.email ?? "";',
  },
  {
    file: PROFILE,
    name: "drop stripe_customer_id from the reply",
    from: "          stripe_customer_id: visible.stripeCustomerId,",
    to: "",
  },
  {
    file: PROFILE,
    name: "answer 200 instead of 500 on a database fault",
    from: '      { error: "Internal server error" },\n      { status: 500 }',
    to: '      { error: "Internal server error" },\n      { status: 200 }',
  },
  // #1049: each fault log line carries describeDbError, never the raw error.
  {
    file: PROFILE,
    name: "log the raw profile error",
    from: 'console.error("Profile API error:", describeDbError(error));',
    to: 'console.error("Profile API error:", error);',
  },
];

const results = [];

for (const mutant of MUTANTS) {
  const original = readFileSync(mutant.file, "utf8");
  const occurrences = original.split(mutant.from).length - 1;
  if (occurrences !== 1) {
    results.push({ ...mutant, verdict: `SKIPPED (${occurrences} matches)` });
    console.log(`SKIPPED   ${mutant.name}`);
    continue;
  }

  let mutated = original.replace(mutant.from, mutant.to);
  if (mutant.prelude) {
    mutated = mutated.replace(mutant.prelude.from, mutant.prelude.to);
  }
  writeFileSync(mutant.file, mutated);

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
    writeFileSync(mutant.file, original);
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
console.log(`| File | Mutation | Verdict |`);
console.log(`| --- | --- | --- |`);
for (const r of results) console.log(`| \`${r.file}\` | ${r.name} | ${r.verdict} |`);
console.log("");
const killedCount = results.filter((r) => r.verdict === "KILLED").length;
console.log(
  `${killedCount}/${results.length} killed, ` +
    `${results.length - killedCount - survivors.length} equivalent, ` +
    `${survivors.length} hollow`,
);
process.exit(survivors.length === 0 ? 0 : 1);
