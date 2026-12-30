/**
 * The cron triggers (wrangler.jsonc) and the routes workers/scheduled.ts calls for them
 * (config/cron-jobs.mjs) must agree, or a trigger fires with no job (workers/scheduled.ts
 * throws) or a job never runs. Replaces the vercel.json `crons` check.
 */
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { describe, test } from "node:test";

import { CRON_JOBS } from "../config/cron-jobs.mjs";

/** wrangler.jsonc, with its full-line `//` comments removed. */
function readWranglerConfig(): {
  name: string;
  triggers?: { crons?: string[] };
  vars?: Record<string, string>;
  d1_databases?: Array<{ binding: string; database_name: string }>;
  routes?: unknown;
} {
  const raw = readFileSync(new URL("../wrangler.jsonc", import.meta.url), "utf8");
  const json = raw
    .split("\n")
    .filter((line) => !/^\s*\/\//.test(line))
    .join("\n");
  return JSON.parse(json);
}

describe("cron triggers", () => {
  const config = readWranglerConfig();
  const crons = config.triggers?.crons ?? [];

  test("every wrangler.jsonc cron has a job, and every job a cron", () => {
    assert.deepEqual([...crons].sort(), Object.keys(CRON_JOBS).sort());
  });

  test("both retention prunes run daily", () => {
    for (const path of [
      "/api/internal/latency/prune",
      "/api/internal/sessions/prune",
    ]) {
      const entry = Object.entries(CRON_JOBS).find(([, p]) => p === path);
      assert.ok(entry, `${path} must be scheduled`);
      assert.match(entry[0], /^\d+ \d+ \* \* \*$/);
    }
  });
});

describe("wrangler.jsonc", () => {
  const config = readWranglerConfig();

  test("is the hyperwhisper-web-prod Worker on its D1 database", () => {
    assert.equal(config.name, "hyperwhisper-web-prod");
    assert.equal(config.vars?.DATABASE_MODE, "d1");
    assert.equal(config.d1_databases?.[0]?.binding, "DB");
    assert.equal(config.d1_databases?.[0]?.database_name, "hyperwhisper-web");
  });

  test("claims no hostname: the custom domains are attached at cutover", () => {
    assert.equal(config.routes, undefined);
  });
});
