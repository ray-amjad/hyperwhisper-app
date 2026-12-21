/**
 * `src/lib/feature-flags/server.ts` wires the evaluator to the real env:
 * the PostHog key and host from the env schema, FEATURE_FLAG_OVERRIDES from
 * the env schema, and DEPLOY_ENV from the Worker var. The env module is
 * replaced; with no PostHog key set, nothing leaves the process.
 */
import assert from "node:assert/strict";
import { createRequire } from "node:module";
import test from "node:test";

import { moduleMock, moduleUrl } from "./module-mock";

const env: Record<string, string | undefined> = {
  NEXT_PUBLIC_POSTHOG_KEY: undefined,
  FEATURE_FLAG_OVERRIDES: "example-flag-do-not-use",
};

moduleMock.module(moduleUrl("../src/env/server.mjs"), {
  namedExports: { env },
});

// "server-only" resolves only inside a Next build; load it as an empty module
// here, the way blog-db-error.test.ts does (installed after mock.module).
const nodeModule = createRequire(import.meta.url)("node:module") as {
  _load: (request: string, ...rest: unknown[]) => unknown;
};
const originalLoad = nodeModule._load;

nodeModule._load = function (request, ...rest) {
  if (request === "server-only") return {};

  return originalLoad.call(this, request, ...rest);
};

// No top-level await here: tsx compiles tests as CommonJS.
async function load() {
  return import("../src/lib/feature-flags/server");
}

test("the override is honoured when DEPLOY_ENV is not production", async () => {
  const { isFeatureEnabled, FEATURE_FLAGS } = await load();

  delete process.env.DEPLOY_ENV;
  assert.equal(
    await isFeatureEnabled(FEATURE_FLAGS.example, { distinctId: "x" }),
    true,
  );
});

test("the override is refused when DEPLOY_ENV is production; no key answers false", async () => {
  const { isFeatureEnabled, FEATURE_FLAGS } = await load();
  const warn = console.warn;
  const lines: unknown[] = [];

  console.warn = (line: unknown) => lines.push(line);
  process.env.DEPLOY_ENV = "production";
  try {
    assert.equal(
      await isFeatureEnabled(FEATURE_FLAGS.example, { distinctId: "x" }),
      false,
    );
  } finally {
    console.warn = warn;
    delete process.env.DEPLOY_ENV;
  }
  assert.match(String(lines[0]), /IGNORED/);
});
