import assert from "node:assert/strict";
import { test } from "node:test";
import tailWorker from "../workers/axiom-tail";

const timestamp = Date.UTC(2026, 0, 1);
const trace = {
  event: { request: { url: "private", headers: { cookie: "private" } } },
  logs: [
    { level: "error", timestamp, message: ["Stripe webhook: private", { detail: "private" }] },
    { level: "warn", timestamp, message: ["private"] },
    { level: "private", timestamp, message: [] },
  ],
  exceptions: [{ message: "private", stack: "private" }],
};

test("a tail batch sends only fixed categories, levels and timestamps", async (t) => {
  const bodies: string[] = [];
  t.mock.method(globalThis, "fetch", async (url: string, init: RequestInit) => {
    assert.equal(url, "https://api.axiom.co/v1/datasets/fixture/ingest");
    assert.equal(init.method, "POST");
    assert.equal(init.redirect, "error");
    assert.ok(new Headers(init.headers).get("Authorization") === "Bearer private");
    bodies.push(String(init.body));
    return new Response(null, { status: 200 });
  });
  const env = { AXIOM_DATASET: "fixture", AXIOM_TOKEN: "private" };
  await tailWorker.tail([trace], {});
  await tailWorker.tail([trace], { AXIOM_DATASET: "fixture" });
  await tailWorker.tail([trace], { AXIOM_TOKEN: "private" });
  await tailWorker.tail([{ logs: [] }], env);
  assert.equal(bodies.length, 0);

  await tailWorker.tail([trace], env);
  assert.equal(bodies.length, 1);
  assert.deepEqual(JSON.parse(bodies[0]), [
    { _time: new Date(timestamp).toISOString(), level: "error", category: "stripe" },
    { _time: new Date(timestamp).toISOString(), level: "warn", category: "other" },
  ]);
});

test("ingest failures never echo the request, response or thrown message", async (t) => {
  const env = { AXIOM_DATASET: "fixture", AXIOM_TOKEN: "private" };
  const send = t.mock.method(globalThis, "fetch", async () => new Response("private", { status: 403 }));
  await assert.rejects(tailWorker.tail([trace], env), /^Error: Axiom ingest failed$/);
  send.mock.mockImplementation(async () => { throw new Error("private"); });
  await assert.rejects(tailWorker.tail([trace], env), /^Error: Axiom ingest failed$/);
});
