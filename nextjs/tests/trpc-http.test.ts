/**
 * The tRPC HTTP entry point and the admin routers behind it: who may reach
 * which procedure over a real HTTP request, what the admin `devices` and
 * `stats` procedures ask their collaborators, and which failures get logged.
 *
 * See `trpc-http-harness.ts` for what is mocked and why. The route handler,
 * the fetch adapter, superjson, the context factory, the auth middleware and
 * the zod parsers all run for real.
 */
import assert from "node:assert/strict";
import { afterEach, beforeEach, describe, test } from "node:test";

import { callTRPCProcedure, TRPCError, type AnyRouter } from "@trpc/server";
import superjson from "superjson";

import {
  behaviour,
  calls,
  adminUser,
  httpMutation,
  httpQuery,
  loadRoot,
  plainUser,
  resetHarness,
} from "./trpc-http-harness";
import {
  formatLogArgs,
  LEAKY_EMAIL,
  LEAKY_KEY,
  leakyDbError,
  leakyLines,
  SESSION_INDEX,
} from "./db-error-fixture";

import { DB_ERROR_MESSAGE } from "@/lib/shared/db-error";

const LICENSE_ID = "33333333-3333-4333-8333-333333333333";

/** Every collaborator call an admin procedure could make. */
function collaboratorCalls() {
  return {
    deviceCounts: calls.deviceCounts.length,
    devicesForLicense: calls.devicesForLicense.length,
    stripeCustomersList: calls.stripeCustomersList.length,
    otherDb: calls.otherDb.length,
  };
}

const NO_CALLS = {
  deviceCounts: 0,
  devicesForLicense: 0,
  stripeCustomersList: 0,
  otherDb: 0,
};

/** Captures console output for one test, then restores it. */
function captureConsole() {
  const original = { error: console.error, debug: console.debug };
  // `rendered` is every call as Node would print it (util.inspect for objects),
  // so a bound param hiding in an error's fields is visible to a leak check.
  const lines = { error: [] as string[], debug: [] as string[], rendered: [] as string[] };
  console.error = (...args: unknown[]) => {
    lines.error.push(args.map(String).join(" "));
    lines.rendered.push(formatLogArgs(args));
  };
  console.debug = (...args: unknown[]) => {
    lines.debug.push(args.map(String).join(" "));
    lines.rendered.push(formatLogArgs(args));
  };
  return {
    lines,
    restore() {
      console.error = original.error;
      console.debug = original.debug;
    },
  };
}

/** Sets NODE_ENV for one test. `process.env` typing makes it read-only. */
function setNodeEnv(value: string | undefined): () => void {
  const env = process.env as Record<string, string | undefined>;
  const before = env.NODE_ENV;
  if (value === undefined) delete env.NODE_ENV;
  else env.NODE_ENV = value;
  return () => {
    if (before === undefined) delete env.NODE_ENV;
    else env.NODE_ENV = before;
  };
}

let restoreEnv: () => void = () => {};
let consoleCapture: ReturnType<typeof captureConsole>;

beforeEach(() => {
  resetHarness();
  restoreEnv = setNodeEnv("production");
  consoleCapture = captureConsole();
});

afterEach(() => {
  consoleCapture.restore();
  restoreEnv();
  resetHarness();
});

describe("the admin namespace over HTTP", () => {
  test("the root router mounts every admin procedure the dashboard calls", async () => {
    const { appRouter } = await loadRoot();
    const adminPaths = Object.keys(appRouter._def.procedures)
      .filter((path) => path.startsWith("admin."))
      .sort();

    assert.deepEqual(adminPaths, [
      "admin.customers.addCredits",
      "admin.customers.grant",
      "admin.customers.list",
      "admin.customers.refund",
      "admin.customers.updateEmail",
      "admin.devices.forLicense",
      "admin.devices.list",
      "admin.stats.get",
    ]);
  });

  test("every admin procedure answers 401 to a caller with no session and reaches nothing", async () => {
    const { appRouter } = await loadRoot();
    const procedures = Object.entries(appRouter._def.procedures).filter(([path]) =>
      path.startsWith("admin."),
    );

    for (const [path, procedure] of procedures) {
      const type = (procedure as unknown as { _def: { type: string } })._def.type;
      const result =
        type === "mutation"
          ? await httpMutation(path, {}, null)
          : await httpQuery(path, undefined, null);

      assert.equal(result.status, 401, `${path} status`);
      assert.equal(result.error?.data.code, "UNAUTHORIZED", `${path} code`);
      assert.equal(result.data, undefined, `${path} leaked data`);
    }
    assert.deepEqual(collaboratorCalls(), NO_CALLS);
  });

  test("every admin procedure answers 403 to a signed-in customer and reaches nothing", async () => {
    const { appRouter } = await loadRoot();
    const procedures = Object.entries(appRouter._def.procedures).filter(([path]) =>
      path.startsWith("admin."),
    );

    for (const [path, procedure] of procedures) {
      const type = (procedure as unknown as { _def: { type: string } })._def.type;
      const result =
        type === "mutation"
          ? await httpMutation(path, {}, plainUser())
          : await httpQuery(path, undefined, plainUser());

      assert.equal(result.status, 403, `${path} status`);
      assert.equal(result.error?.data.code, "FORBIDDEN", `${path} code`);
      assert.equal(result.error?.message, "Admin access required", `${path} message`);
    }
    assert.deepEqual(collaboratorCalls(), NO_CALLS);
  });

  test("a role that only contains the word admin is still refused", async () => {
    const result = await httpQuery("admin.devices.list", undefined, plainUser({ role: "Admin" }));

    assert.equal(result.status, 403);
    assert.deepEqual(collaboratorCalls(), NO_CALLS);
  });

  test("the session is read from the request's own headers", async () => {
    await httpQuery("admin.stats.get");

    assert.equal(calls.getSession.length, 1);
    assert.equal(calls.getSession[0].get("cookie"), "hw-session=abc");
  });

  test("a customer procedure still needs a session over HTTP", async () => {
    const result = await httpQuery("customer.credits", undefined, null);

    assert.equal(result.status, 401);
    assert.equal(result.error?.data.code, "UNAUTHORIZED");
    assert.deepEqual(collaboratorCalls(), NO_CALLS);
  });

  test("an unknown procedure path is a 404, not a 500", async () => {
    const result = await httpQuery("admin.devices.dropAll");

    assert.equal(result.status, 404);
    assert.equal(result.error?.data.code, "NOT_FOUND");
    assert.deepEqual(collaboratorCalls(), NO_CALLS);
  });
});

describe("admin.devices.list", () => {
  test("defaults the last-active window to 30 days and returns the rows", async () => {
    behaviour.deviceCounts = [
      {
        licenseKeyId: LICENSE_ID,
        email: "buyer@example.com",
        licenseKey: "HW-FAKE-0000-0003",
        deviceCount: 3,
      },
    ];

    const result = await httpQuery("admin.devices.list");

    assert.equal(result.status, 200);
    assert.deepEqual(calls.deviceCounts, [30]);
    assert.deepEqual(result.data, {
      devices: behaviour.deviceCounts,
      total: 1,
      nextCursor: null,
      days: 30,
    });
  });

  test("passes an explicit window through and echoes it back", async () => {
    const result = await httpQuery("admin.devices.list", { days: 7 });

    assert.equal(result.status, 200);
    assert.deepEqual(calls.deviceCounts, [7]);
    assert.deepEqual(result.data, { devices: [], total: 0, nextCursor: null, days: 7 });
  });

  // #1948: the table asks for one page of keys at a time.
  function seedKeys(n: number) {
    behaviour.deviceCounts = Array.from({ length: n }, (_, i) => ({
      licenseKeyId: `key-${i}`,
      email: `buyer${i}@example.com`,
      licenseKey: `HW-FAKE-${String(i).padStart(4, "0")}`,
      deviceCount: 1,
    }));
  }

  test("pages 50 keys by default and points nextCursor at the next page", async () => {
    seedKeys(120);

    const first = await httpQuery("admin.devices.list", { days: 30 });
    const data = first.data as { devices: unknown[]; total: number; nextCursor: number | null };
    assert.equal(first.status, 200);
    assert.equal(data.devices.length, 50);
    assert.equal(data.total, 120);
    assert.equal(data.nextCursor, 50);

    const last = await httpQuery("admin.devices.list", { days: 30, cursor: 100 });
    const lastData = last.data as typeof data;
    assert.equal(lastData.devices.length, 20);
    assert.equal(lastData.nextCursor, null);
  });

  test("passes limit and search through, and the total counts the matches", async () => {
    seedKeys(30);

    const result = await httpQuery("admin.devices.list", {
      days: 30,
      search: "BUYER1",
      limit: 5,
    });
    const data = result.data as { devices: Array<{ licenseKeyId: string }>; total: number; nextCursor: number | null };
    assert.equal(result.status, 200);
    // buyer1, buyer10 to buyer19: 11 matches, the first 5 on this page.
    assert.equal(data.total, 11);
    assert.deepEqual(
      data.devices.map((d) => d.licenseKeyId),
      ["key-1", "key-10", "key-11", "key-12", "key-13"],
    );
    assert.equal(data.nextCursor, 5);
  });

  for (const input of [{ limit: 0 }, { limit: 101 }, { cursor: -1 }, { search: "x".repeat(201) }]) {
    test(`refuses ${JSON.stringify(input).slice(0, 40)} before it reaches the database`, async () => {
      const result = await httpQuery("admin.devices.list", input);

      assert.equal(result.status, 400);
      assert.equal(result.error?.data.code, "BAD_REQUEST");
      assert.deepEqual(calls.deviceCounts, []);
    });
  }

  for (const days of [0, -5]) {
    test(`refuses a window of ${days} days before it reaches the database`, async () => {
      const result = await httpQuery("admin.devices.list", { days });

      assert.equal(result.status, 400);
      assert.equal(result.error?.data.code, "BAD_REQUEST");
      assert.deepEqual(calls.deviceCounts, []);
    });
  }

  test("a database failure is a 500 that carries the error message and is logged", async () => {
    behaviour.dbError = new Error("connection reset");

    const result = await httpQuery("admin.devices.list");

    assert.equal(result.status, 500);
    assert.equal(result.error?.data.code, "INTERNAL_SERVER_ERROR");
    assert.equal(result.error?.message, "connection reset");
    assert.ok(
      consoleCapture.lines.error.some((line) =>
        line.includes(
          "tRPC failed on query admin.devices.list: INTERNAL_SERVER_ERROR - connection reset",
        ),
      ),
      consoleCapture.lines.error.join("\n"),
    );
  });

  test("a non-Error rejection gets the generic message", async () => {
    behaviour.dbError = "boom";

    const result = await httpQuery("admin.devices.list");

    assert.equal(result.status, 500);
    assert.equal(result.error?.message, "Failed to fetch device counts");
  });
});

describe("admin.devices.forLicense", () => {
  test("asks for one license's devices with the given window", async () => {
    const seen = new Date("2026-09-01T12:00:00Z");
    behaviour.devices = [
      {
        deviceId: "device-a",
        deviceName: "Test Mac",
        createdAt: new Date("2026-08-01T00:00:00Z"),
        lastValidatedAt: seen,
      },
    ];

    const result = await httpQuery("admin.devices.forLicense", {
      licenseKeyId: LICENSE_ID,
      days: 14,
    });

    assert.equal(result.status, 200);
    assert.deepEqual(calls.devicesForLicense, [
      {
        licenseKeyId: LICENSE_ID,
        days: 14,
        page: { limit: 50, offset: 0, search: undefined },
      },
    ]);
    const data = result.data as { devices: Array<{ lastValidatedAt: Date }> };
    assert.deepEqual(data, { devices: behaviour.devices, total: 1, nextCursor: null });
    // superjson keeps the Date a Date across the wire.
    assert.ok(data.devices[0].lastValidatedAt instanceof Date);
  });

  test("leaves the window unset when the caller gives none", async () => {
    await httpQuery("admin.devices.forLicense", { licenseKeyId: LICENSE_ID });

    assert.deepEqual(calls.devicesForLicense, [
      {
        licenseKeyId: LICENSE_ID,
        days: undefined,
        page: { limit: 50, offset: 0, search: undefined },
      },
    ]);
  });

  // #1661: a key can hold over a thousand devices; the list is paged.
  function fakeDevices(n: number, from = 0) {
    return Array.from({ length: n }, (_, i) => ({
      deviceId: `device-${from + i}`,
      deviceName: null,
      createdAt: new Date("2026-08-01T00:00:00Z"),
      lastValidatedAt: new Date("2026-09-01T00:00:00Z"),
    }));
  }

  test("a full page with more behind it names the next page's offset", async () => {
    behaviour.devices = fakeDevices(50);
    behaviour.deviceTotal = 1284;

    const result = await httpQuery("admin.devices.forLicense", { licenseKeyId: LICENSE_ID });

    assert.equal(result.status, 200);
    const data = result.data as { devices: unknown[]; total: number; nextCursor: number | null };
    assert.equal(data.devices.length, 50);
    assert.equal(data.total, 1284);
    assert.equal(data.nextCursor, 50);
  });

  test("the cursor, limit and search reach the query, and the last page ends the list", async () => {
    behaviour.devices = fakeDevices(34, 1250);
    behaviour.deviceTotal = 1284;

    const result = await httpQuery("admin.devices.forLicense", {
      licenseKeyId: LICENSE_ID,
      cursor: 1250,
      limit: 50,
      search: "mac_%",
    });

    assert.equal(result.status, 200);
    assert.deepEqual(calls.devicesForLicense, [
      {
        licenseKeyId: LICENSE_ID,
        days: undefined,
        page: { limit: 50, offset: 1250, search: "mac_%" },
      },
    ]);
    assert.equal((result.data as { nextCursor: number | null }).nextCursor, null);
  });

  test("a full page that reaches the total ends the list", async () => {
    behaviour.devices = fakeDevices(50);
    behaviour.deviceTotal = 50;

    const result = await httpQuery("admin.devices.forLicense", { licenseKeyId: LICENSE_ID });

    assert.equal((result.data as { nextCursor: number | null }).nextCursor, null);
  });

  for (const bad of [
    { limit: 0 },
    { limit: 101 },
    { limit: 2.5 },
    { cursor: -1 },
    { search: "x".repeat(201) },
  ]) {
    test(`refuses ${JSON.stringify(bad).slice(0, 40)} before it reaches the database`, async () => {
      const result = await httpQuery("admin.devices.forLicense", {
        licenseKeyId: LICENSE_ID,
        ...bad,
      });

      assert.equal(result.status, 400);
      assert.deepEqual(calls.devicesForLicense, []);
    });
  }

  test("refuses a license id that is not a UUID before it reaches the database", async () => {
    const result = await httpQuery("admin.devices.forLicense", {
      licenseKeyId: "1 OR 1=1",
    });

    assert.equal(result.status, 400);
    assert.equal(result.error?.data.code, "BAD_REQUEST");
    assert.deepEqual(calls.devicesForLicense, []);
  });

  test("a database failure is a 500 with the generic message for a non-Error", async () => {
    behaviour.dbError = { reason: "opaque" };

    const result = await httpQuery("admin.devices.forLicense", { licenseKeyId: LICENSE_ID });

    assert.equal(result.status, 500);
    assert.equal(result.error?.message, "Failed to fetch devices for license");
  });

  test("a database Error keeps its message", async () => {
    behaviour.dbError = new Error("timeout");

    const result = await httpQuery("admin.devices.forLicense", { licenseKeyId: LICENSE_ID });

    assert.equal(result.status, 500);
    assert.equal(result.error?.message, "timeout");
  });
});

describe("admin.stats.get", () => {
  test("counts the Stripe customers from one page of 100", async () => {
    behaviour.stripeCustomers = [{ id: "cus_a" }, { id: "cus_b" }, { id: "cus_c" }];

    const result = await httpQuery("admin.stats.get");

    assert.equal(result.status, 200);
    assert.deepEqual(calls.stripeCustomersList, [{ limit: 100 }]);
    assert.deepEqual(result.data, {
      totalCustomers: 3,
      totalCreditsUsed: 0,
      stripeCustomers: 3,
    });
  });

  test("a Stripe failure reads as zero customers, not an error", async () => {
    behaviour.stripeError = new Error("No API key provided");

    const result = await httpQuery("admin.stats.get");

    assert.equal(result.status, 200);
    assert.deepEqual(result.data, {
      totalCustomers: 0,
      totalCreditsUsed: 0,
      stripeCustomers: 0,
    });
  });
});

describe("error logging in the route", () => {
  test("in production a 4xx is not logged at all", async () => {
    await httpQuery("admin.stats.get", undefined, plainUser());
    await httpQuery("admin.devices.list", { days: 0 });

    assert.deepEqual(consoleCapture.lines.error, []);
    assert.deepEqual(consoleCapture.lines.debug, []);
  });

  test("in development a 4xx is a debug line, not an error line", async () => {
    restoreEnv();
    restoreEnv = setNodeEnv("development");

    await httpQuery("admin.stats.get", undefined, plainUser());

    assert.ok(
      consoleCapture.lines.debug.some((line) =>
        line.includes("tRPC failed on query admin.stats.get: FORBIDDEN - Admin access required"),
      ),
      consoleCapture.lines.debug.join("\n"),
    );
    assert.ok(
      !consoleCapture.lines.error.some((line) => line.startsWith("tRPC failed")),
      "a 4xx must not be promoted to console.error",
    );
    // The stack is printed in development, and only there.
    assert.ok(
      consoleCapture.lines.error.some((line) => line.includes("TRPCError")),
      consoleCapture.lines.error.join("\n"),
    );
  });

  test("in production a 5xx is logged without the stack", async () => {
    behaviour.dbError = new Error("connection reset");

    await httpQuery("admin.devices.list");

    const trpcLines = consoleCapture.lines.error.filter((line) => line.startsWith("tRPC failed"));
    assert.equal(trpcLines.length, 1);
    assert.ok(
      !consoleCapture.lines.error.some((line) => /\n\s+at /.test(line)),
      "production must not print a stack trace",
    );
  });

  test("the logged path names the procedure that failed, for a mutation too", async () => {
    restoreEnv();
    restoreEnv = setNodeEnv("development");

    await httpMutation("admin.customers.grant", { email: "x@example.com" }, plainUser());

    assert.ok(
      consoleCapture.lines.debug.some((line) =>
        line.startsWith("tRPC failed on mutation admin.customers.grant: FORBIDDEN"),
      ),
      consoleCapture.lines.debug.join("\n"),
    );
  });
});


describe("a database error's bound params never leave the server (#1049)", () => {
  /** The response body, raw, must not carry the fixture's address or key. */
  function assertBodyClean(raw: string): void {
    assert.ok(!raw.toLowerCase().includes(LEAKY_EMAIL.toLowerCase()), raw);
    assert.ok(!raw.toLowerCase().includes(LEAKY_KEY.toLowerCase()), raw);
    assert.ok(!raw.includes("Failed query"), raw);
  }

  /** admin.customers.grant has no catch: findAccountByKey's failure escapes to tRPC. */
  async function grantWithLeakyDb() {
    behaviour.dbError = leakyDbError();
    behaviour.dbErrorOn = "findAccountByKey";
    return httpMutation("admin.customers.grant", { email: LEAKY_EMAIL });
  }

  for (const env of ["production", "development"]) {
    test(`in ${env}, an uncaught DrizzleQueryError reaches neither the log nor the client`, async () => {
      restoreEnv();
      restoreEnv = setNodeEnv(env);

      const result = await grantWithLeakyDb();

      assert.deepEqual(calls.otherDb, ["findAccountByKey"]);
      assert.equal(result.status, 500);
      assert.equal(result.error?.data.code, "INTERNAL_SERVER_ERROR");
      assert.equal(result.error?.message, DB_ERROR_MESSAGE);
      assertBodyClean(result.raw);
      assert.deepEqual(leakyLines(consoleCapture.lines.rendered), []);
      // The operator still gets a line naming the procedure, plus the SQLSTATE
      // and constraint describeDbError keeps.
      const logged = consoleCapture.lines.rendered.find((line) =>
        line.startsWith(
          `tRPC failed on mutation admin.customers.grant: INTERNAL_SERVER_ERROR - ${DB_ERROR_MESSAGE}`,
        ),
      );
      assert.ok(logged, consoleCapture.lines.rendered.join("\n"));
      assert.ok(logged.includes("23505") && logged.includes(SESSION_INDEX), logged);
    });
  }

  test("with tRPC's isDev on, a DB error ships no stack but any other error still does", async () => {
    const { appRouter } = await loadRoot();
    const config = appRouter._def._config as { isDev: boolean };
    const isDevBefore = config.isDev;
    config.isDev = true;
    try {
      const leaky = await grantWithLeakyDb();
      assert.equal(leaky.status, 500);
      assert.equal(leaky.error?.message, DB_ERROR_MESSAGE);
      assert.deepEqual(calls.otherDb, ["findAccountByKey"]);
      // Deleted, not blanked: `stack: undefined` ships `"stack":null` plus
      // superjson meta, which would mark this 500 as a DB fault.
      assert.equal("stack" in (leaky.error?.data ?? { stack: "missing error" }), false);
      assert.ok(!leaky.raw.includes("\"stack\""), leaky.raw);
      assertBodyClean(leaky.raw);

      // Positive control: the toggle above really turns data.stack on.
      behaviour.dbError = new Error("connection reset");
      const plain = await httpQuery("admin.devices.list");
      assert.match(plain.error?.data.stack ?? "", /connection reset/);
    } finally {
      config.isDev = isDevBefore;
    }
  });

  for (const [path, input] of [
    ["admin.devices.list", undefined],
    ["admin.devices.forLicense", { licenseKeyId: LICENSE_ID }],
  ] as const) {
    test(`${path} answers a DrizzleQueryError with the boundary's message and logs it redacted`, async () => {
      behaviour.dbError = leakyDbError();

      const result = await httpQuery(path, input);

      assert.equal(result.status, 500);
      assert.equal(result.error?.message, "Database error");
      assertBodyClean(result.raw);
      assert.deepEqual(leakyLines(consoleCapture.lines.rendered), []);
      assert.ok(
        consoleCapture.lines.rendered.some((line) => line.includes(SESSION_INDEX)),
        consoleCapture.lines.rendered.join("\n"),
      );
    });
  }
});

describe("the boundary rewrites only a 5xx caused by a DB error (#1049)", () => {
  /**
   * A one-procedure router built from the app's own `t` (so the real
   * errorFormatter runs) and served by the real fetch adapter: no router in
   * the app throws a 4xx with a DB cause today, and this pins what one gets.
   */
  async function throwOverHttp(error: unknown) {
    const { createTRPCRouter, publicProcedure } = await import("@/server/api/trpc");
    const { fetchRequestHandler } = await import("@trpc/server/adapters/fetch");
    const router = createTRPCRouter({
      boom: publicProcedure.query(() => {
        throw error;
      }),
    });
    const res = await fetchRequestHandler({
      endpoint: "/api/trpc",
      req: new Request("https://hyperwhisper.test/api/trpc/boom"),
      router,
      createContext: () => ({ user: null, isAdmin: false, headers: new Headers() }),
    });
    const raw = await res.text();
    const body = JSON.parse(raw) as { error: Parameters<typeof superjson.deserialize>[0] };
    return {
      status: res.status,
      raw,
      error: superjson.deserialize(body.error) as { message: string; data: Record<string, unknown> },
    };
  }

  test("a 4xx TRPCError whose cause is a DB error keeps its own message", async () => {
    const result = await throwOverHttp(
      new TRPCError({
        code: "CONFLICT",
        message: "That email already belongs to another account",
        cause: leakyDbError(),
      }),
    );

    assert.equal(result.status, 409);
    assert.equal(result.error.message, "That email already belongs to another account");
    assert.deepEqual(leakyLines([result.raw]), [], result.raw);
  });

  test("a 5xx TRPCError whose cause is a DB error ships DB_ERROR_MESSAGE and no stack key, even with isDev on", async () => {
    const { appRouter } = await loadRoot();
    const config = appRouter._def._config as { isDev: boolean };
    const isDevBefore = config.isDev;
    config.isDev = true;
    try {
      const result = await throwOverHttp(
        new TRPCError({ code: "INTERNAL_SERVER_ERROR", message: "wrapped", cause: leakyDbError() }),
      );

      assert.equal(result.status, 500);
      assert.equal(result.error.message, DB_ERROR_MESSAGE);
      assert.equal("stack" in result.error.data, false);
      assert.ok(!result.raw.includes("\"stack\""), result.raw);
      assert.deepEqual(leakyLines([result.raw]), [], result.raw);

      // Positive control: the same 5xx without a DB cause keeps message and stack.
      const plain = await throwOverHttp(
        new TRPCError({ code: "INTERNAL_SERVER_ERROR", message: "wrapped", cause: new Error("x") }),
      );
      assert.equal(plain.error.message, "wrapped");
      assert.equal(typeof plain.error.data.stack, "string");
    } finally {
      config.isDev = isDevBefore;
    }
  });
});

describe("admin.devices never puts a DB error's text in its TRPCError (#1049)", () => {
  /** Calls the procedure with no HTTP boundary, so the formatter cannot help. */
  async function callDevices(path: "list" | "forLicense", input: unknown) {
    const { devicesRouter } = await import("@/server/api/routers/admin/devices");
    return callTRPCProcedure({
      router: devicesRouter as unknown as AnyRouter,
      path,
      getRawInput: async () => input,
      ctx: { user: adminUser(), isAdmin: true, headers: new Headers() },
      type: "query",
      signal: undefined,
      batchIndex: 0,
    });
  }

  for (const [path, input] of [
    ["list", undefined],
    ["forLicense", { licenseKeyId: LICENSE_ID }],
  ] as const) {
    test(`devices.${path} throws DB_ERROR_MESSAGE and keeps the DB error on cause`, async () => {
      const dbError = leakyDbError();
      behaviour.dbError = dbError;

      await assert.rejects(callDevices(path, input), (error: unknown) => {
        assert.ok(error instanceof TRPCError, String(error));
        assert.equal(error.code, "INTERNAL_SERVER_ERROR");
        assert.equal(error.message, DB_ERROR_MESSAGE);
        assert.equal(error.cause, dbError);
        assert.deepEqual(leakyLines([error.message, error.stack ?? ""]), []);
        return true;
      });
    });
  }
});

test("harness: dbErrorOn with no dbError still trips the unexpected-call alarm", async () => {
  behaviour.dbErrorOn = "findAccountByKey";

  const result = await httpMutation("admin.customers.grant", { email: LEAKY_EMAIL });

  assert.equal(result.status, 500);
  assert.match(result.error?.message ?? "", /unexpected db-layer call: findAccountByKey/);
});

test("download.recordDownload logs an unexpected DB error in its outer catch redacted (#1049)", async () => {
  behaviour.downloadOuterError = leakyDbError();

  const {downloadRequest} = await import("./download-screen");
  const response = await downloadRequest("recordDownload","mutation",{email:LEAKY_EMAIL});
  const raw = await response.text();
  const result = {status:response.status,raw,error:JSON.parse(raw).error};

  assert.equal(result.status, 500);
  assert.equal(result.error?.message, "Internal server error");
  assert.deepEqual(leakyLines([result.raw]), [], result.raw);
  assert.deepEqual(leakyLines(consoleCapture.lines.rendered), []);
  assert.ok(
    consoleCapture.lines.rendered.some(
      (line) => line.startsWith("Error processing download request:") && line.includes(SESSION_INDEX),
    ),
    consoleCapture.lines.rendered.join("\n"),
  );
});
