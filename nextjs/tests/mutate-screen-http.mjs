/**
 * Mutation proof for tests/screen-http.test.ts.
 *
 * Each entry below does ONE exact string replace in one source file behind
 * the screen HTTP routes, runs the one test file, then puts the source back. A
 * mutant that still PASSES means the tests are hollow there.
 *
 * This file is a tool, not a test. `npm test` globs `tests/*.test.ts`, so it
 * is never picked up by the suite.
 *
 *   node tests/mutate-screen-http.mjs
 */
import { execFileSync } from "node:child_process";
import { readFileSync, writeFileSync } from "node:fs";

const TEST = "tests/screen-http.test.ts";

const DEVICES = "src/lib/portal/admin/devices.ts";
const STATS = "src/lib/portal/admin/stats.ts";
const HARNESS = "tests/screen-http-harness.ts";
// recordDownload's body (and its outer catch) lives in the appcast module.
const DOWNLOAD = "server/api/routers/download-appcast.ts";

const SHARED = "src/server/http/app/shared.ts";
const ROOT = "src/server/http/app/register.ts";
const ADMIN = "src/server/http/app/admin.ts";

const MUTANTS = [
  {
    file: SHARED,
    name: "build the context from empty headers",
    from: "screenCaller(c.req.raw)",
    to: "screenCaller(new Request(c.req.url))",
  },
  {
    file: ROOT,
    name: "serve the router under a different endpoint",
    from: "\"/api/app/admin\"",
    to: "\"/api/other/admin\"",
  },
  {
    file: SHARED,
    name: "treat every error as a server error",
    from: "status[code] >= 500",
    to: "status[code] >= 400",
  },
  {
    file: SHARED,
    name: "never log a server error",
    from: "if (serverError || dev)",
    to: "if (dev)",
  },
  {
    file: SHARED,
    name: "log a dev 4xx as an error",
    from: "console.debug(line)",
    to: "console.error(line)",
  },
  {
    file: SHARED,
    name: "print the stack in production too",
    from: "if (dev && !dbError && error.stack)",
    to: "if (!dbError && error.stack)",
  },
  {
    file: SHARED,
    name: "never print the stack",
    from: "if (dev && !dbError && error.stack)",
    to: "if (false)",
  },
  {
    file: SHARED,
    name: "drop the path from the log line",
    from: "${path}: ${code}",
    to: "<no-path>: ${code}",
  },
  // #1049: a DB error's params stay out of the log line and the dev stack.
  {
    file: SHARED,
    name: "never recognise a DB error in onError",
    from: "const dbError = isDbError(cause);",
    to: "const dbError = false;",
  },
  {
    file: SHARED,
    name: "log a DB error's raw message",
    from: "${dbError ? DB_ERROR_MESSAGE : message}",
    to: "${failure.message}",
  },
  {
    file: SHARED,
    name: "log the raw DB error beside the line",
    from: "...(dbError ? [describeDbError(cause)] : [])",
    to: "...(dbError ? [cause] : [])",
  },
  {
    file: SHARED,
    name: "drop the redacted DB diagnosis from the line",
    from: "...(dbError ? [describeDbError(cause)] : [])",
    to: "",
  },
  {
    file: SHARED,
    name: "print a DB error's stack in development",
    from: "if (dev && !dbError && error.stack)",
    to: "if (dev && error.stack)",
  },
  {
    file: ROOT,
    name: "unmount the admin namespace",
    from: "app.route(\"/api/app/admin\", groups.admin);",
    to: "",
  },
  {
    file: ADMIN,
    name: "unmount admin devices",
    from: "\"/devices/list\"",
    to: "\"/unmounted/list\"",
  },
  {
    file: SHARED,
    name: "make devices.list public",
    from: "if (!hasOperation(c)) return next();",
    to: "if (!hasOperation(c) || c.req.path.endsWith(\"/devices/list\")) return next();",
  },
  {
    file: SHARED,
    name: "make devices.forLicense signed-in only",
    from: "if (admin && !caller.isAdmin)",
    to: "if (admin && !caller.isAdmin && !c.req.path.endsWith(\"/devices/forLicense\"))",
  },
  {
    file: DEVICES,
    name: "default window of 7 days",
    from: "const days = input?.days ?? 30;",
    to: "const days = input?.days ?? 7;",
  },
  {
    file: DEVICES,
    name: "ignore the caller's window",
    from: "getDeviceCountsPerLicense(days, {",
    to: "getDeviceCountsPerLicense(30, {",
  },
  {
    file: DEVICES,
    name: "allow a zero or negative window",
    from: "const daysInput = z.number().int().min(1).max(3650);",
    to: "const daysInput = z.number().int().max(3650);",
  },
  {
    file: DEVICES,
    name: "accept any string as a license id",
    from: "licenseKeyId: z.string().uuid(),",
    to: "licenseKeyId: z.string(),",
  },
  {
    file: DEVICES,
    name: "drop the forLicense window",
    from: "input.days,",
    to: "undefined,",
  },
  {
    file: DEVICES,
    name: "answer 400 instead of 500 on a db failure (list)",
    from: "} catch (error) {\n    console.error(\"Device counts fetch error:\", describeDbError(error));\n    throw new ApiError({\n      code: \"INTERNAL_SERVER_ERROR\",",
    to: "} catch (error) {\n      console.error(\"Device counts fetch error:\", describeDbError(error));\n      throw new ApiError({\n        code: \"BAD_REQUEST\",",
  },
  {
    file: DEVICES,
    name: "hide the Error message (list)",
    from: "message: safeErrorMessage(error, \"Failed to fetch device counts\"),",
    to: "message: \"Failed to fetch device counts\",",
  },
  {
    file: DEVICES,
    name: "hide the Error message (forLicense)",
    from: "message: safeErrorMessage(error, \"Failed to fetch devices for license\"),",
    to: "message: \"Failed to fetch devices for license\",",
  },
  {
    file: DEVICES,
    name: "put a DB error's raw message in the throw (list)",
    from: "message: safeErrorMessage(error, \"Failed to fetch device counts\"),",
    to: "message: error instanceof Error ? error.message : \"Failed to fetch device counts\",",
  },
  {
    file: DEVICES,
    name: "put a DB error's raw message in the throw (forLicense)",
    from: "message: safeErrorMessage(error, \"Failed to fetch devices for license\"),",
    to: "message: error instanceof Error ? error.message : \"Failed to fetch devices for license\",",
  },
  {
    file: DEVICES,
    name: "drop the DB error's cause (list)",
    from: "\"Failed to fetch device counts\"),\n      // A DB error never enters the message; `cause` keeps it for the server (#1049).\n      cause: error,",
    to: "\"Failed to fetch device counts\"),",
  },
  {
    file: DEVICES,
    name: "drop the DB error's cause (forLicense)",
    from: "\"Failed to fetch devices for license\"),\n      cause: error,",
    to: "\"Failed to fetch devices for license\"),",
  },
  {
    file: DEVICES,
    name: "log the raw DB error (list)",
    from: "console.error(\"Device counts fetch error:\", describeDbError(error));",
    to: "console.error(\"Device counts fetch error:\", error);",
  },
  {
    file: DEVICES,
    name: "log the raw DB error (forLicense)",
    from: "console.error(\"Devices for license fetch error:\", describeDbError(error));",
    to: "console.error(\"Devices for license fetch error:\", error);",
  },
  {
    file: SHARED,
    name: "make stats.get signed-in only",
    from: "if (admin && !caller.isAdmin)",
    to: "if (admin && !caller.isAdmin && !c.req.path.endsWith(\"/stats/get\"))",
  },
  {
    file: STATS,
    name: "page of 10, not 100",
    from: "stripe.customers.list({ limit: 100 })",
    to: "stripe.customers.list({ limit: 10 })",
  },
  {
    file: STATS,
    name: "report zero Stripe customers",
    from: "stripeCustomers = allCustomers.data.length;",
    to: "stripeCustomers = 0;",
  },
  {
    file: STATS,
    name: "let a Stripe failure escape",
    from: "} catch {\n      // Stripe not configured\n    }",
    to: "} finally {\n      // Stripe not configured\n    }",
  },
  {
    file: SHARED,
    name: "send a DB error's shape unchanged",
    from: "serverError && dbError ? DB_ERROR_MESSAGE : failure.message",
    to: "failure.message",
  },
  {
    file: SHARED,
    name: "rewrite a 4xx's own message too",
    from: "serverError && dbError ? DB_ERROR_MESSAGE : failure.message",
    to: "dbError ? DB_ERROR_MESSAGE : failure.message",
  },
  {
    file: SHARED,
    name: "rewrite every 5xx, DB cause or not",
    from: "serverError && dbError ? DB_ERROR_MESSAGE : failure.message",
    to: "serverError ? DB_ERROR_MESSAGE : failure.message",
  },
  {
    file: SHARED,
    name: "send a DB error's raw message",
    from: "serverError && dbError ? DB_ERROR_MESSAGE : failure.message",
    to: "serverError && dbError ? String(cause) : failure.message",
  },
  {
    file: SHARED,
    name: "send a DB error's stack when isDev",
    from: "{ error: { code, message, issues } }",
    to: "{ error: { code, message, issues, stack: dev ? error.stack : undefined } }",
  },
  {
    file: SHARED,
    name: "blank the stack instead of deleting it",
    from: "{ error: { code, message, issues } }",
    to: "{ error: { code, message, issues, stack: \"\" } }",
  },
  {
    file: HARNESS,
    name: "harness: dbErrorOn alone silences the unexpected-call alarm",
    from: "if (name === behaviour.dbErrorOn && behaviour.dbError !== null) {",
    to: "if (name === behaviour.dbErrorOn) {",
  },
  {
    file: DOWNLOAD,
    name: "log the raw download-request error",
    from: "console.error(\"Error processing download request:\", describeDbError(error));",
    to: "console.error(\"Error processing download request:\", error);",
  },
  {
    file: "src/lib/session-sign-in-method.ts",
    name: "admin check matches role case-insensitively",
    from: "session?.user?.role === \"admin\" &&",
    to: "session?.user?.role?.toLowerCase() === \"admin\" &&",
  },
  {
    file: SHARED,
    name: "admin gate forgets the admin check",
    from: "if (admin && !caller.isAdmin)",
    to: "if (false)",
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

  const mutated = original.replace(mutant.from, mutant.to);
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
