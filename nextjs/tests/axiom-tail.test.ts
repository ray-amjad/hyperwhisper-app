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

test("unknown messages send only fixed categories, levels and timestamps", async (t) => {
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

test("failed operations keep only known event names and database diagnostics", async (t) => {
  let body = "";
  t.mock.method(globalThis, "fetch", async (_url: string, init: RequestInit) => {
    body = String(init.body);
    return new Response();
  });
  const refund = "Stripe webhook: Error processing refund:";
  const messages = [
    [refund, { kind: "DrizzleQueryError", code: "23505", query: "private", params: ["private"] }],
    [refund, { kind: "DatabaseError", code: "private" }],
    ["Stripe webhook: Error processing dispute:", { kind: "private", code: "private" }],
    [refund + " private", { kind: "DatabaseError", code: "23505" }],
  ];
  const logs = messages.map((message) => ({ level: "error", timestamp, message }));
  await tailWorker.tail([{ logs }], { AXIOM_DATASET: "fixture", AXIOM_TOKEN: "private" });
  const base = { _time: new Date(timestamp).toISOString(), level: "error", category: "stripe" };
  assert.deepEqual(JSON.parse(body), [
    { ...base, event: "stripe.refund_failed", kind: "DrizzleQueryError", code: "23505" },
    { ...base, event: "stripe.refund_failed", kind: "DatabaseError" },
    { ...base, event: "stripe.dispute_failed" },
    base,
  ]);
});

test("ingest failures never echo the request, response or thrown message", async (t) => {
  const env = { AXIOM_DATASET: "fixture", AXIOM_TOKEN: "private" };
  const send = t.mock.method(globalThis, "fetch", async () => new Response("private", { status: 403 }));
  await assert.rejects(tailWorker.tail([trace], env), /^Error: Axiom ingest failed$/);
  send.mock.mockImplementation(async () => { throw new Error("private"); });
  await assert.rejects(tailWorker.tail([trace], env), /^Error: Axiom ingest failed$/);
});
