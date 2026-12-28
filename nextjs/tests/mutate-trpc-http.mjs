/**
 * Mutation proof for tests/trpc-http.test.ts.
 *
 * Each entry below does ONE exact string replace in one source file behind
 * the tRPC HTTP route, runs the one test file, then puts the source back. A
 * mutant that still PASSES means the tests are hollow there.
 *
 * This file is a tool, not a test. `npm test` globs `tests/*.test.ts`, so it
 * is never picked up by the suite.
 *
 *   node tests/mutate-trpc-http.mjs
 */
import { execFileSync } from "node:child_process";
import { readFileSync, writeFileSync } from "node:fs";

const TEST = "tests/trpc-http.test.ts";

const ROUTE = "app/api/trpc/[trpc]/route.ts";
const ROOT = "server/api/root.ts";
const ADMIN = "server/api/routers/admin/index.ts";
const DEVICES = "server/api/routers/admin/devices.ts";
const STATS = "server/api/routers/admin/stats.ts";
const TRPC = "server/api/trpc.ts";
const HARNESS = "tests/trpc-http-harness.ts";
// recordDownload's body (and its outer catch) lives in the appcast module.
const DOWNLOAD = "server/api/routers/download-appcast.ts";

const MUTANTS = [
  {
    file: ROUTE,
    name: "build the context from empty headers",
    from: "    headers: req.headers,",
    to: "    headers: new Headers(),",
  },
  {
    file: ROUTE,
    name: "serve the router under a different endpoint",
    from: '    endpoint: "/api/trpc",',
    to: '    endpoint: "/api/rpc",',
  },
  {
    file: ROUTE,
    name: "treat every error as a server error",
    from: "const isServerError = httpStatus >= 500;",
    to: "const isServerError = httpStatus >= 400;",
  },
  {
    file: ROUTE,
    name: "never log a server error",
    from: "const isServerError = httpStatus >= 500;",
    to: "const isServerError = false;",
  },
  {
    file: ROUTE,
    name: "log a dev 4xx as an error",
    from: "          console.debug(message);",
    to: "          console.error(message);",
  },
  {
    file: ROUTE,
    name: "print the stack in production too",
    from: "if (isDev && error.stack && !dbError) {",
    to: "if (error.stack && !dbError) {",
  },
  {
    file: ROUTE,
    name: "never print the stack",
    from: "if (isDev && error.stack && !dbError) {",
    to: "if (false) {",
  },
  {
    file: ROUTE,
    name: "drop the path from the log line",
    from: "${path ?? \"<no-path>\"}",
    to: "<no-path>",
  },
  // #1049: a DB error's params stay out of the log line and the dev stack.
  {
    file: ROUTE,
    name: "never recognise a DB error in onError",
    from: "const dbError = isDbError(error.cause);",
    to: "const dbError = false;",
  },
  {
    file: ROUTE,
    name: "log a DB error's raw message",
    from: "${dbError ? DB_ERROR_MESSAGE : error.message}",
    to: "${error.message}",
  },
  {
    file: ROUTE,
    name: "log the raw DB error beside the line",
    from: "...(dbError ? [describeDbError(error.cause)] : [])",
    to: "...(dbError ? [error.cause] : [])",
  },
  {
    file: ROUTE,
    name: "drop the redacted DB diagnosis from the line",
    from: "...(dbError ? [describeDbError(error.cause)] : [])",
    to: "",
  },
  {
    file: ROUTE,
    name: "print a DB error's stack in development",
    from: "if (isDev && error.stack && !dbError) {",
    to: "if (isDev && error.stack) {",
  },
  {
    file: ROOT,
    name: "unmount the admin namespace",
    from: "  admin: adminRouter,\n",
    to: "",
  },
  {
    file: ADMIN,
    name: "unmount admin devices",
    from: "  devices: devicesRouter,\n",
    to: "",
  },
  {
    file: DEVICES,
    name: "make devices.list public",
    from: "  list: adminProcedure",
    to: "  list: publicProcedure",
    prelude: {
      from: "import { createTRPCRouter, adminProcedure } from",
      to: "import { createTRPCRouter, adminProcedure, publicProcedure } from",
    },
  },
  {
    file: DEVICES,
    name: "make devices.forLicense signed-in only",
    from: "  forLicense: adminProcedure",
    to: "  forLicense: protectedProcedure",
    prelude: {
      from: "import { createTRPCRouter, adminProcedure } from",
      to: "import { createTRPCRouter, adminProcedure, protectedProcedure } from",
    },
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
    from: "const rows = await getDeviceCountsPerLicense(days);",
    to: "const rows = await getDeviceCountsPerLicense(30);",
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
    from: "          input.days,\n",
    to: "          undefined,\n",
  },
  {
    file: DEVICES,
    name: "answer 400 instead of 500 on a db failure (list)",
    from: '      } catch (error) {\n        console.error("Device counts fetch error:", describeDbError(error));\n        throw new TRPCError({\n          code: "INTERNAL_SERVER_ERROR",',
    to: '      } catch (error) {\n        console.error("Device counts fetch error:", describeDbError(error));\n        throw new TRPCError({\n          code: "BAD_REQUEST",',
  },
  {
    file: DEVICES,
    name: "hide the Error message (list)",
    from: 'message: safeErrorMessage(error, "Failed to fetch device counts"),',
    to: 'message: "Failed to fetch device counts",',
  },
  {
    file: DEVICES,
    name: "hide the Error message (forLicense)",
    from: 'message: safeErrorMessage(error, "Failed to fetch devices for license"),',
    to: 'message: "Failed to fetch devices for license",',
  },
  {
    file: DEVICES,
    name: "put a DB error's raw message in the throw (list)",
    from: 'message: safeErrorMessage(error, "Failed to fetch device counts"),',
    to: 'message: error instanceof Error ? error.message : "Failed to fetch device counts",',
  },
  {
    file: DEVICES,
    name: "put a DB error's raw message in the throw (forLicense)",
    from: 'message: safeErrorMessage(error, "Failed to fetch devices for license"),',
    to: 'message: error instanceof Error ? error.message : "Failed to fetch devices for license",',
  },
  {
    file: DEVICES,
    name: "drop the DB error's cause (list)",
    from: '"Failed to fetch device counts"),\n          // A DB error never enters the message; `cause` keeps it for the server (#1049).\n          cause: error,',
    to: '"Failed to fetch device counts"),',
  },
  {
    file: DEVICES,
    name: "drop the DB error's cause (forLicense)",
    from: '"Failed to fetch devices for license"),\n          cause: error,',
    to: '"Failed to fetch devices for license"),',
  },
  {
    file: DEVICES,
    name: "log the raw DB error (list)",
    from: 'console.error("Device counts fetch error:", describeDbError(error));',
    to: 'console.error("Device counts fetch error:", error);',
  },
  {
    file: DEVICES,
    name: "log the raw DB error (forLicense)",
    from: 'console.error("Devices for license fetch error:", describeDbError(error));',
    to: 'console.error("Devices for license fetch error:", error);',
  },
  {
    file: STATS,
    name: "make stats.get signed-in only",
    from: "  get: adminProcedure.query(",
    to: "  get: protectedProcedure.query(",
    prelude: {
      from: "import { createTRPCRouter, adminProcedure } from",
      to: "import { createTRPCRouter, adminProcedure, protectedProcedure } from",
    },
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
    from: "      } catch {\n        // Stripe not configured\n      }",
    to: "      } finally {\n        // Stripe not configured\n      }",
  },
  {
    file: TRPC,
    name: "send a DB error's shape unchanged",
    from: "if (shape.data.httpStatus < 500 || !isDbError(error.cause)) return shape;",
    to: "return shape;",
  },
  {
    file: TRPC,
    name: "rewrite a 4xx's own message too",
    from: "if (shape.data.httpStatus < 500 || !isDbError(error.cause)) return shape;",
    to: "if (!isDbError(error.cause)) return shape;",
  },
  {
    file: TRPC,
    name: "rewrite every 5xx, DB cause or not",
    from: "if (shape.data.httpStatus < 500 || !isDbError(error.cause)) return shape;",
    to: "if (shape.data.httpStatus < 500) return shape;",
  },
  {
    file: TRPC,
    name: "send a DB error's raw message",
    from: "return { ...shape, message: DB_ERROR_MESSAGE, data };",
    to: "return { ...shape, data };",
  },
  {
    file: TRPC,
    name: "send a DB error's stack when isDev",
    from: "delete data.stack;",
    to: "",
  },
  {
    file: TRPC,
    name: "blank the stack instead of deleting it",
    from: "delete data.stack;",
    to: "data.stack = undefined;",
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
    from: 'console.error("Error processing download request:", describeDbError(error));',
    to: 'console.error("Error processing download request:", error);',
  },
  {
    file: "src/lib/session-sign-in-method.ts",
    name: "admin check matches role case-insensitively",
    from: 'session?.user?.role === "admin" &&',
    to: 'session?.user?.role?.toLowerCase() === "admin" &&',
  },
  {
    file: TRPC,
    name: "admin gate forgets the admin check",
    from: "  if (!ctx.isAdmin) {",
    to: "  if (false) {",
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
