/**
 * The server feature-flag helper, `src/lib/feature-flags/` (registry,
 * FEATURE_FLAG_OVERRIDES parser, and the PostHog `/flags` evaluator).
 *
 * Every case drives `createFeatureFlagEvaluator` with an injected fetch,
 * clock and warn sink, so nothing leaves the process. The key below is a
 * made-up placeholder.
 */
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test, { describe } from "node:test";

import {
  createFeatureFlagEvaluator,
  type EvaluatorEnv,
  FLAGS_CACHE_TTL_MS,
  FLAGS_TIMEOUT_MS,
  FLAGS_USER_AGENT,
  parseFlagsResponse,
} from "../src/lib/feature-flags/evaluator";
import {
  FEATURE_FLAGS,
  isKnownFeatureFlag,
} from "../src/lib/feature-flags/flags";
import { parseFeatureFlagOverrides } from "../src/lib/feature-flags/overrides";

const FLAG = FEATURE_FLAGS.example;
const SUBJECT = { distinctId: "019a-anon-id" };

const BASE_ENV: EvaluatorEnv = {
  apiKey: "phc_placeholder_not_a_key",
  host: "https://flags.example.test",
  overrides: undefined,
  deployEnv: undefined,
};

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { "Content-Type": "application/json" },
  });
}

function flagsBody(entry: Record<string, unknown>): unknown {
  return {
    flags: { [FLAG]: { key: FLAG, ...entry } },
    errorsWhileComputingFlags: false,
    requestId: "req-1",
  };
}

interface Harness {
  ask: (subject?: unknown, flag?: string) => Promise<boolean>;
  calls: Array<{ url: string; init: RequestInit | undefined }>;
  warnings: string[];
  clock: { t: number };
  cacheSize: () => number;
}

function harness(
  respond: (call: number) => Promise<Response>,
  env: Partial<EvaluatorEnv> = {},
  extra: { timeoutMs?: number; maxEntries?: number } = {},
): Harness {
  const calls: Harness["calls"] = [];
  const warnings: string[] = [];
  const clock = { t: 1_000_000 };
  const evaluator = createFeatureFlagEvaluator({
    env: () => ({ ...BASE_ENV, ...env }),
    fetch: (async (url: string | URL | Request, init?: RequestInit) => {
      calls.push({ url: String(url), init });

      return respond(calls.length);
    }) as typeof fetch,
    now: () => clock.t,
    warn: (line) => warnings.push(line),
    ...extra,
  });

  return {
    // `args.length`, not a default, so an explicit `undefined` subject
    // reaches the evaluator as `undefined`.
    ask: (...args: unknown[]) =>
      evaluator.isFeatureEnabled(
        (args.length > 1 ? args[1] : FLAG) as typeof FLAG,
        (args.length > 0 ? args[0] : SUBJECT) as typeof SUBJECT,
      ),
    calls,
    warnings,
    clock,
    cacheSize: evaluator.cacheSize,
  };
}

describe("registry", () => {
  test("holds only the example flag, marked example only", () => {
    assert.deepEqual(FEATURE_FLAGS, { example: "example-flag-do-not-use" });
    assert.ok(isKnownFeatureFlag("example-flag-do-not-use"));
    assert.ok(!isKnownFeatureFlag("example"));
    assert.ok(!isKnownFeatureFlag(undefined));
    const source = readFileSync(
      new URL("../src/lib/feature-flags/flags.ts", import.meta.url),
      "utf8",
    );

    assert.match(source, /EXAMPLE ONLY/);
  });
});

describe("PostHog /flags evaluation", () => {
  test("a boolean flag that is enabled is on, and the request is the /flags?v=2 shape", async () => {
    const h = harness(async () => jsonResponse(flagsBody({ enabled: true })));

    assert.equal(
      await h.ask({ distinctId: "u1", personProperties: { email: "a@example.test" } }),
      true,
    );
    assert.equal(h.calls.length, 1);
    assert.equal(h.calls[0].url, "https://flags.example.test/flags?v=2");
    assert.equal(h.calls[0].init?.method, "POST");
    assert.ok(h.calls[0].init?.signal, "the fetch carries an abort signal");
    assert.deepEqual(JSON.parse(String(h.calls[0].init?.body)), {
      api_key: BASE_ENV.apiKey,
      distinct_id: "u1",
      person_properties: { email: "a@example.test" },
    });
  });

  test("the request identifies as a server runtime (posthog-node User-Agent, no Origin or Referer)", async () => {
    const h = harness(async () => jsonResponse(flagsBody({ enabled: true })));

    await h.ask();
    const headers = new Headers(h.calls[0].init?.headers);

    assert.equal(FLAGS_USER_AGENT, "posthog-node/5.0.0 (hyperwhisper-feature-flags)");
    assert.match(headers.get("user-agent") ?? "", /^posthog-node\/\d+\.\d+\.\d+ /);
    assert.equal(headers.get("user-agent"), FLAGS_USER_AGENT);
    assert.equal(headers.get("origin"), null);
    assert.equal(headers.get("referer"), null);
  });

  test("a disabled flag, and a flag missing from the answer, are off", async () => {
    assert.equal(
      await harness(async () => jsonResponse(flagsBody({ enabled: false }))).ask(),
      false,
    );
    assert.equal(
      await harness(async () => jsonResponse({ flags: {} })).ask(),
      false,
    );
  });

  test("a multivariate variant string is off", async () => {
    const h = harness(async () =>
      jsonResponse(flagsBody({ enabled: true, variant: "test" })),
    );

    assert.equal(await h.ask(), false);
  });

  test("a quota-limited answer is off", async () => {
    const h = harness(async () =>
      jsonResponse({ flags: {}, quotaLimited: ["feature_flags"] }),
    );

    assert.equal(await h.ask(), false);
  });

  test("a fetch that throws answers false and warns (not an error log)", async () => {
    const h = harness(async () => {
      throw new TypeError("network down");
    });

    assert.equal(await h.ask(), false);
    assert.equal(h.warnings.length, 1);
    assert.match(h.warnings[0], /network down/);
  });

  test("a non-2xx answer is off", async () => {
    const h = harness(async () => jsonResponse(flagsBody({ enabled: true }), 500));

    assert.equal(await h.ask(), false);
  });

  test("a body that is not JSON, or not the /flags shape, is off", async () => {
    const notJson = harness(
      async () => new Response("<html>oops</html>", { status: 200 }),
    );

    assert.equal(await notJson.ask(), false);
    const wrongShape = harness(async () => jsonResponse({ featureFlags: true }));

    assert.equal(await wrongShape.ask(), false);
    assert.equal(parseFlagsResponse(null), null);
    assert.equal(parseFlagsResponse({ flags: [] }), null);
  });

  test("no answer within the deadline is off, and the fetch is aborted", async () => {
    const h = harness(
      async () => new Promise<Response>(() => {}),
      {},
      { timeoutMs: 20 },
    );
    const started = Date.now();

    assert.equal(await h.ask(), false);
    const signal = h.calls[0].init?.signal ?? undefined;

    assert.ok(Date.now() - started < 1_000);
    assert.equal(signal?.aborted, true);
    assert.match(h.warnings.join("\n"), /did not answer within 20 ms/);
    assert.equal(FLAGS_TIMEOUT_MS, 1_500);
  });

  test("a missing or blank key answers false without a request", async () => {
    for (const apiKey of [undefined, "", "  "]) {
      const h = harness(async () => jsonResponse(flagsBody({ enabled: true })), {
        apiKey,
      });

      assert.equal(await h.ask(), false);
      assert.equal(h.calls.length, 0);
    }
  });

  test("no subject, or an empty distinct id, answers false without a request", async () => {
    const h = harness(async () => jsonResponse(flagsBody({ enabled: true })));

    for (const subject of [null, undefined, {}, { distinctId: "" }, { distinctId: "  " }]) {
      assert.equal(await h.ask(subject), false);
    }
    assert.equal(h.calls.length, 0);
  });

  test("a flag that is not in the registry answers false with a warning", async () => {
    const h = harness(async () =>
      jsonResponse({ flags: { "not-registered": { enabled: true } } }),
    );

    assert.equal(await h.ask(SUBJECT, "not-registered"), false);
    assert.equal(h.calls.length, 0);
    assert.match(h.warnings[0], /not in the registry/);
  });

  test("never rejects, even when the env reader throws", async () => {
    const evaluator = createFeatureFlagEvaluator({
      env: () => {
        throw new Error("env exploded");
      },
      warn: () => {},
    });

    assert.equal(await evaluator.isFeatureEnabled(FLAG, SUBJECT), false);
  });
});

describe("cache", () => {
  test("a second ask within 30 s is served from the cache; after 30 s it refetches", async () => {
    const h = harness(async (n) =>
      jsonResponse(flagsBody({ enabled: n === 1 })),
    );

    assert.equal(await h.ask(), true);
    h.clock.t += FLAGS_CACHE_TTL_MS - 1;
    assert.equal(await h.ask(), true);
    assert.equal(h.calls.length, 1);
    h.clock.t += 2;
    assert.equal(await h.ask(), false);
    assert.equal(h.calls.length, 2);
  });

  test("the cache is per distinct id", async () => {
    const h = harness(async () => jsonResponse(flagsBody({ enabled: true })));

    await h.ask({ distinctId: "a" });
    await h.ask({ distinctId: "b" });
    await h.ask({ distinctId: "a" });
    assert.equal(h.calls.length, 2);
  });

  test("the same id with different person properties is two lookups", async () => {
    // An email-targeted rollout: without the email the flag is off, with it on.
    const h = harness(async (n) => jsonResponse(flagsBody({ enabled: n === 2 })));

    assert.equal(await h.ask({ distinctId: "u1" }), false);
    assert.equal(
      await h.ask({ distinctId: "u1", personProperties: { email: "a@example.test" } }),
      true,
      "the earlier answer without the email is not reused",
    );
    assert.equal(h.calls.length, 2);
    assert.deepEqual(
      JSON.parse(String(h.calls[1].init?.body)).person_properties,
      { email: "a@example.test" },
    );
  });

  test("the same properties in another key order share one entry", async () => {
    const h = harness(async () => jsonResponse(flagsBody({ enabled: true })));

    await h.ask({ distinctId: "u1", personProperties: { email: "a@example.test", plan: "pro" } });
    await h.ask({ distinctId: "u1", personProperties: { plan: "pro", email: "a@example.test" } });
    assert.equal(h.calls.length, 1);
  });

  test("concurrent asks share a request only when the properties match", async () => {
    const pending: Array<(r: Response) => void> = [];
    const h = harness(
      () =>
        new Promise<Response>((resolve) => {
          pending.push(resolve);
        }),
    );
    const asks = [
      h.ask({ distinctId: "u1" }),
      h.ask({ distinctId: "u1", personProperties: { email: "a@example.test" } }),
      h.ask({ distinctId: "u1", personProperties: { email: "a@example.test" } }),
    ];

    await new Promise((r) => setTimeout(r, 0));
    assert.equal(h.calls.length, 2);
    pending[0](jsonResponse(flagsBody({ enabled: false })));
    pending[1](jsonResponse(flagsBody({ enabled: true })));
    assert.deepEqual(await Promise.all(asks), [false, true, true]);
  });

  test("concurrent asks for one subject share one request", async () => {
    let release: (r: Response) => void = () => {};
    const h = harness(
      () =>
        new Promise<Response>((resolve) => {
          release = resolve;
        }),
    );
    const asks = [h.ask(), h.ask(), h.ask()];

    await new Promise((r) => setTimeout(r, 0));
    release(jsonResponse(flagsBody({ enabled: true })));
    assert.deepEqual(await Promise.all(asks), [true, true, true]);
    assert.equal(h.calls.length, 1);
  });

  test("a failure is remembered briefly (5 s), not for 30 s", async () => {
    const h = harness(async (n) => {
      if (n === 1) throw new TypeError("down");

      return jsonResponse(flagsBody({ enabled: true }));
    });

    assert.equal(await h.ask(), false);
    h.clock.t += 1_000;
    assert.equal(await h.ask(), false);
    assert.equal(h.calls.length, 1, "an outage costs one wait per window");
    h.clock.t += 5_000;
    assert.equal(await h.ask(), true);
    assert.equal(h.calls.length, 2);
  });

  test("the cache is bounded and evicts the oldest subject", async () => {
    const h = harness(
      async () => jsonResponse(flagsBody({ enabled: true })),
      {},
      { maxEntries: 2 },
    );

    await h.ask({ distinctId: "a" });
    await h.ask({ distinctId: "b" });
    await h.ask({ distinctId: "c" });
    assert.equal(h.cacheSize(), 2);
    await h.ask({ distinctId: "b" });
    assert.equal(h.calls.length, 3, "b is still cached");
    await h.ask({ distinctId: "a" });
    assert.equal(h.calls.length, 4, "a was evicted");
  });

  test("warnings are throttled", async () => {
    const h = harness(async () => {
      throw new TypeError("down");
    });

    for (const id of ["a", "b", "c"]) await h.ask({ distinctId: id });
    assert.equal(h.calls.length, 3);
    assert.equal(h.warnings.length, 1);
  });
});

describe("FEATURE_FLAG_OVERRIDES parser", () => {
  const parse = (raw: string | undefined) => {
    const { values, rejected } = parseFeatureFlagOverrides(raw);

    return { values: Object.fromEntries(Array.from(values.entries())), rejected };
  };

  test("empty or unset is nothing", () => {
    assert.deepEqual(parse(undefined), { values: {}, rejected: [] });
    assert.deepEqual(parse(""), { values: {}, rejected: [] });
    assert.deepEqual(parse(" , ,"), { values: {}, rejected: [] });
  });

  test("bare key is on, !key is off", () => {
    assert.deepEqual(parse(FLAG).values, { [FLAG]: true });
    assert.deepEqual(parse(`!${FLAG}`).values, { [FLAG]: false });
  });

  test("key=on|true|1 and key=off|false|0, any case, with whitespace", () => {
    for (const word of ["on", "true", "1", "ON", " True "]) {
      assert.deepEqual(parse(` ${FLAG} = ${word}`).values, { [FLAG]: true }, word);
    }
    for (const word of ["off", "false", "0", "OFF"]) {
      assert.deepEqual(parse(`${FLAG}=${word}`).values, { [FLAG]: false }, word);
    }
  });

  test("an unknown key or value is dropped; the rest applies", () => {
    assert.deepEqual(parse(`nope,${FLAG}=maybe,${FLAG}`), {
      values: { [FLAG]: true },
      rejected: ["nope", `${FLAG}=maybe`],
    });
  });

  test("the last mention wins", () => {
    assert.deepEqual(parse(`${FLAG},!${FLAG}`).values, { [FLAG]: false });
    assert.deepEqual(parse(`!${FLAG},${FLAG}=1`).values, { [FLAG]: true });
  });
});

describe("FEATURE_FLAG_OVERRIDES in the evaluator", () => {
  const offInPostHog = async () => jsonResponse(flagsBody({ enabled: false }));

  test("honoured off production, before PostHog and without a request", async () => {
    for (const deployEnv of [undefined, "", "preview", "staging", "development"]) {
      const h = harness(offInPostHog, { overrides: FLAG, deployEnv });

      assert.equal(await h.ask(), true, String(deployEnv));
      assert.equal(h.calls.length, 0);
    }
  });

  test("an override applies even with no subject or no key", async () => {
    const h = harness(offInPostHog, { overrides: FLAG, apiKey: undefined });

    assert.equal(await h.ask(null), true);
  });

  test("!key forces a flag off that PostHog has on", async () => {
    const h = harness(async () => jsonResponse(flagsBody({ enabled: true })), {
      overrides: `!${FLAG}`,
    });

    assert.equal(await h.ask(), false);
    assert.equal(h.calls.length, 0);
  });

  test("refused on production (DEPLOY_ENV=production) with a warning; PostHog decides", async () => {
    const h = harness(offInPostHog, { overrides: FLAG, deployEnv: "production" });

    assert.equal(await h.ask(), false);
    assert.equal(h.calls.length, 1);
    assert.match(h.warnings[0], /IGNORED/);
    await h.ask();
    assert.equal(h.warnings.length, 1, "the refusal warning is throttled");
  });

  test("an unknown key in the list warns once and the rest applies", async () => {
    const h = harness(offInPostHog, { overrides: `typo-flag,${FLAG}` });

    assert.equal(await h.ask(), true);
    assert.equal(await h.ask(), true);
    assert.equal(h.warnings.length, 1);
    assert.match(h.warnings[0], /typo-flag/);
  });
});
