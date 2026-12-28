/**
 * A region the transcribe service no longer runs in (Fly's 2027 region
 * consolidation; our own cut to six regions) must not keep a frozen column on
 * /latency and /choosing-a-model for the rest of the 90-day window. buildMatrix
 * drops every row of a region with no recent attempt.
 *
 * "server-only" and the database are mocked, as in blog-db-error.test.ts,
 * because neither resolves under node --test.
 */
import assert from "node:assert/strict";
import { createRequire } from "node:module";
import { test } from "node:test";

import { moduleMock, moduleUrl } from "./module-mock";

moduleMock.module(moduleUrl("../src/db/index.ts"), {
  namedExports: { db: { select: () => { throw new Error("no db in this test"); } } },
});
const nodeModule = createRequire(import.meta.url)("node:module") as {
  _load: (request: string, ...rest: unknown[]) => unknown;
};
const load = nodeModule._load;
nodeModule._load = function (request, ...rest) {
  if (request === "server-only") return {};
  return load.call(this, request, ...rest);
};

const MODULE_PATH = "../src/content/latency.ts";

function row(region: string, recent: boolean, provider: string | null = null, samples = "10") {
  return {
    vendor: "deepgram",
    provider,
    model: provider ? "nova-3-general" : null,
    region,
    samples,
    p50: "900",
    p95: "2000",
    p99: "3000",
    errorRate: "0",
    recent,
  };
}

test("a region with no recent attempt gets no column, cells or samples", async () => {
  const { buildMatrix } = (await import(MODULE_PATH)) as typeof import("../src/content/latency");
  const matrix = buildMatrix([
    row("iad", true),
    row("iad", true, "deepgram"),
    row("syd", false, null, "7"),
    row("syd", false, "deepgram", "7"),
  ]);
  assert.deepEqual(matrix.regions, ["iad"]);
  assert.equal(matrix.totalSamples, 10);
  assert.deepEqual(matrix.vendors[0].cells.map((c) => c.region), ["iad"]);
  assert.deepEqual(matrix.vendors[0].models[0].cells.map((c) => c.region), ["iad"]);
});

test("one recent row keeps the whole region, older model rows included", async () => {
  const { buildMatrix } = (await import(MODULE_PATH)) as typeof import("../src/content/latency");
  const matrix = buildMatrix([row("sin", true), row("sin", false, "deepgram")]);
  assert.deepEqual(matrix.regions, ["sin"]);
  assert.equal(matrix.vendors[0].models.length, 1);
});
