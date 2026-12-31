import assert from "node:assert/strict";
import { after, before, beforeEach, test } from "node:test";
import * as Sentry from "@sentry/cloudflare";
import { Hono } from "hono";
import type { AppEnv } from "../workers/platform/scope";
import { initServerErrorTracking } from "../sentry.server.config";
import { requestStorage } from "../lib/platform/request-scope";
import { ApiError } from "../src/lib/api/errors";
import { accountKeyRow } from "./account-key-fixture";
import { captureConsole, moduleMock, moduleUrl } from "./module-mock";
import {
  behaviour, calls, checkoutEvent, disputeEvent, fakeEnv, loadStripeWebhookRoute,
  refundEvent, resetHarness, webhookRequest,
} from "./stripe-webhook-route-harness";

const marker = "private-fixture";
const fail = () => { throw new Error(marker, { cause: new Error(marker) }); };
const limiter = { limit: async () => ({ success: true }) };
let failWrite = false;
moduleMock.module(moduleUrl("../src/lib/db-layer.ts"), {
  namedExports: {
    findAccountByKey: () => failWrite ? accountKeyRow() : fail(),
    getCreditBalance: fail, deductCreditBalance: fail, upsertDeviceValidation: fail,
  },
});
moduleMock.module(moduleUrl("../lib/rate-limit.ts"), {
  namedExports: {
    licenseCreditsRateLimiter: limiter,
    licenseValidateRateLimiter: limiter,
    licenseValidateCloudRateLimiter: limiter,
  },
});
moduleMock.module(moduleUrl("../src/lib/portal/caller.ts"), {
  namedExports: { screenCaller: fail },
});

const saved = process.env.SENTRY_DSN;
const sent: string[] = [];
let logs: ReturnType<typeof captureConsole>;

before(() => {
  logs = captureConsole(["log", "error", "warn"]);
  process.env.SENTRY_DSN = "https://public@example.invalid/1";
  initServerErrorTracking({
    transport: (opts) => Sentry.createTransport(opts, async ({ body }) => {
      sent.push(typeof body === "string" ? body : new TextDecoder().decode(body));
      return { statusCode: 200 };
    }),
  });
});
beforeEach(() => {
  sent.length = logs.lines.length = 0;
  failWrite = false;
  resetHarness();
});
after(async () => {
  logs.restore();
  await Sentry.close(2000);
  if (saved === undefined) delete process.env.SENTRY_DSN;
  else process.env.SENTRY_DSN = saved;
});

async function check(method?: string, route?: string) {
  await Sentry.flush(2000);
  assert.ok(![...sent, ...logs.lines].join("").includes(marker), "private input escaped");
  assert.equal(sent.length, route ? 1 : 0);
  if (route) {
    const event = JSON.parse(sent[0].split("\n")[2]);
    assert.deepEqual(event.tags, { method, route, routeType: "route" });
    assert.equal(event.exception.values.length, 1);
    assert.equal(event.request, undefined);
    return event.exception.values[0];
  }
}

for (const [method, route, status] of [
  ["POST", "/api/license/activate", 500],
  ["POST", "/api/license/validate", 500],
  ["GET", "/api/license/credits", 500],
  ["GET", "/api/account/credits", 500],
  ["POST", "/api/license/credits", 500],
  ["POST", "/api/license/credits", 409],
] as const) {
  test(`${method} ${route} reports one caught ${status}`, async () => {
    const { register } = await import("../src/server/http/license/register");
    const app = new Hono<AppEnv>();
    register(app);
    failWrite = status === 409;
    // The credits charge answers HyperWhisper Cloud only.
    fakeEnv.HYPERWHISPER_INTERNAL_SECRET = marker;
    const response = await app.request(`${route}?license_key=${marker}`, {
      method,
      headers: { "x-internal-secret": marker },
      body: method === "POST" ? JSON.stringify({ license_key: marker, amount: 10 }) : undefined,
    });
    assert.equal(response.status, status);
    await check(method, route);
  });
}

test("a failed device write reports once without invalidating the key", async () => {
  const { register } = await import("../src/server/http/license/register");
  const app = new Hono<AppEnv>();
  register(app);
  failWrite = true;
  const route = "/api/license/validate";
  const response = await app.request(route, {
    method: "POST",
    body: JSON.stringify({ license_key: marker, device_id: marker, device_name: marker }),
  });
  assert.equal(response.status, 200);
  assert.deepEqual(await response.json(), { valid: true });
  const exception = await check("POST", route);
  assert.equal(exception.value, "Device tracking error:");
  assert.equal(exception.stacktrace.frames.at(-1).filename, "caught-server-errors.test.ts");
});

test("refund faults retain the kind and original code location without raw details", async () => {
  const { POST } = await loadStripeWebhookRoute();
  fakeEnv.STRIPE_WEBHOOK_SECRET = marker;
  behaviour.verifiedEvent = refundEvent();
  const message = `${marker}\n    at ${marker}.js:1:2`;
  for (const [error, kind, line] of [
    [Object.assign(new Error(message), { query: "select ?", params: [marker] }), "DatabaseError", 23],
    [new TypeError(message, { cause: new Error(marker) }), "TypeError", 41],
  ] as const) {
    sent.length = 0;
    error.name = marker;
    error.stack = `${error}\n    at ${marker} (assets/refunds.js:${line}:7)`;
    behaviour.refundError = error;
    const response = await POST(webhookRequest(behaviour.verifiedEvent, { "stripe-signature": marker }));
    assert.equal(response.status, 500);
    const exception = await check("POST", "/api/webhooks/stripe");
    assert.equal(exception.type, kind);
    assert.equal(exception.value, "Stripe webhook: Error processing refund:");
    const frame = exception.stacktrace.frames.at(-1);
    assert.match(frame.filename, /refunds\.js$/);
    assert.equal(frame.lineno, line);
    assert.equal(frame.colno, 7);
  }
});

for (const [event, field] of [
  [checkoutEvent({ purchaseType: "credits" }), "creditError"],
  [refundEvent(), "refundError"],
  [disputeEvent(), "disputeError"],
] as const) {
  test(`Stripe ${field} reports once and still requests retry`, async () => {
    const { POST } = await loadStripeWebhookRoute();
    fakeEnv.STRIPE_WEBHOOK_SECRET = marker;
    behaviour.verifiedEvent = event;
    behaviour[field] = new Error(marker);
    const response = await POST(webhookRequest(event, { "stripe-signature": marker }));
    assert.equal(response.status, 500);
    await check("POST", "/api/webhooks/stripe");
  });
}

test("Stripe configuration faults report once, invalid signatures stay quiet", async () => {
  const { POST } = await loadStripeWebhookRoute();
  const request = () => webhookRequest(marker, { "stripe-signature": marker });
  assert.equal((await POST(request())).status, 500);
  await check("POST", "/api/webhooks/stripe");
  sent.length = 0;
  fakeEnv.STRIPE_WEBHOOK_SECRET = marker;
  behaviour.verifyError = marker;
  assert.equal((await POST(request())).status, 400);
  await check();
});

test("reporting failure preserves the Stripe reply and does not repeat the operation", async () => {
  const { POST } = await loadStripeWebhookRoute();
  fakeEnv.STRIPE_WEBHOOK_SECRET = marker;
  behaviour.verifiedEvent = refundEvent();
  behaviour.refundError = new Error(marker);
  const request = webhookRequest(behaviour.verifiedEvent, { "stripe-signature": marker });
  const response = await requestStorage.run(
    { request, env: {}, ctx: { waitUntil: fail } },
    () => POST(request),
  );
  assert.equal(response.status, 500);
  assert.equal(calls.chargeRefunded.length, 1);
  await check("POST", "/api/webhooks/stripe");
});

test("a handled procedure failure reports once through the legacy adapter", async () => {
  const { screenError } = await import("../src/server/http/app/shared");
  const group = new Hono().onError(screenError).get("/read", () => {
    throw new ApiError({ code: "INTERNAL_SERVER_ERROR", message: marker, cause: new Error(marker) });
  });
  moduleMock.module(moduleUrl("../src/server/http/app/register.ts"), {
    namedExports: { groups: { fixture: group } },
  });
  const { registerLegacy } = await import("../src/server/http/app/legacy");
  const legacy = "trpc";
  const app = new Hono<AppEnv>();
  registerLegacy(app);
  const ctx = { waitUntil() {}, passThroughOnException() {}, props: {} };
  const response = await app.request(`/api/${legacy}/fixture.read?input=${marker}`, {}, {}, ctx);
  assert.equal(response.status, 500);
  await check("GET", "/read");
  sent.length = 0;
  assert.equal((await app.request(`/api/${legacy}/missing`, {}, {}, ctx)).status, 404);
  await check();
});
