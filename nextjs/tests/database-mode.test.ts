/** The switch in `src/db/backend.ts`, and the write pause of the cutover. */
import assert from "node:assert/strict";
import test from "node:test";

process.env.DATABASE_MODE = "postgres-readonly";
process.env.SKIP_ENV_VALIDATION = "1";
process.env.PLANETSCALE_DATABASE_URL = "postgres://localhost/test";

test("an unset mode is Postgres, and an unknown one refuses to start", async () => {
  const { parseDatabaseMode } = await import("../src/db/backend");

  assert.equal(parseDatabaseMode(undefined), "postgres");
  assert.equal(parseDatabaseMode(" d1 "), "d1");
  assert.equal(parseDatabaseMode("d1-readonly"), "d1-readonly");
  assert.throws(() => parseDatabaseMode("sqlite"), /Unknown DATABASE_MODE/);
});

test("postgres-readonly refuses every write before it is sent", async () => {
  const { db } = await import("../src/db/index");
  const { WRITES_PAUSED } = await import("../src/db/backend");
  const schema = await import("../src/db/schema");
  const refused = { message: WRITES_PAUSED };

  assert.throws(() => db.insert(schema.emails), refused);
  assert.throws(() => db.update(schema.emails), refused);
  assert.throws(() => db.delete(schema.emails), refused);
  assert.throws(() => db.transaction(async () => undefined), refused);
  assert.doesNotThrow(() => db.select().from(schema.emails));
});

test("an idle Postgres client error logs only its name and code", async (t) => {
  const { db } = await import("../src/db/index");
  const { requestStorage } = await import("../lib/platform/request-scope");
  const warn = t.mock.method(console, "warn", () => {});
  const scope = {
    request: new Request("https://example.test/en/blog"),
    env: {},
    ctx: { waitUntil() {} },
  };
  const pool = requestStorage.run(scope, () => db.$client);
  const error = Object.assign(
    new Error("connection details and query parameters"),
    { code: "ECONNRESET" },
  );


  pool.emit("error", error);
  assert.deepEqual(
    warn.mock.calls.map((call) => call.arguments),
    [["[db] pool client error", { name: "Error", code: "ECONNRESET" }]],
  );
});
