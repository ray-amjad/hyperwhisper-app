import assert from "node:assert/strict";
import test from "node:test";
import { Hono } from "hono";
import type { AppEnv } from "@/workers/platform/scope";
import { moduleMock, moduleUrl } from "./module-mock";

moduleMock.module(moduleUrl("../src/lib/auth.ts"), {
  namedExports: { getPortalSession: async () => null },
});
moduleMock.module(moduleUrl("../src/env/server.mjs"), {
  namedExports: { env: {} },
});
moduleMock.module(moduleUrl("../lib/clients/stripe.ts"), {
  namedExports: { stripe: {}, stripeRefundApi: {} },
});
moduleMock.module(moduleUrl("../src/lib/db-layer.ts"), {
  namedExports: { upsertEmail: assert.fail },
});
moduleMock.module(moduleUrl("../lib/services/email.ts"), {
  namedExports: { emailService: {} },
});
moduleMock.module(moduleUrl("../lib/rate-limit.ts"), {
  namedExports: { downloadEmailRateLimiter: { limit: assert.fail } },
});

async function screens() {
  const { register } = await import("../src/server/http/app/register");
  const app = new Hono<AppEnv>();
  register(app);
  return app;
}

test("every mounted screen operation has an explicit access policy and changes check Origin", async () => {
  const { isPublic, requireUser, requireAdmin, ownOrigin } = await import(
    "../src/server/http/app/shared"
  );
  const { groups } = await import("../src/server/http/app/register");
  const actual = new Set<string>();
  for (const [name, { routes }] of Object.entries(groups))
    for (const [i, route] of routes.entries()) {
      if (route.method === "ALL") continue;
      const prefix = routes
        .slice(0, i)
        .filter((r) => r.method === "ALL" && r.path === "/*")
        .map((r) => r.handler);
      const policy = [isPublic, requireUser, requireAdmin].filter((handler) =>
        prefix.includes(handler),
      );
      assert.equal(policy.length, 1, route.path);
      if (route.method !== "GET")
        assert.ok(prefix.includes(ownOrigin), route.path);
      actual.add(
        [
          route.method,
          "/api/app/" + name + route.path,
          policy[0] === isPublic
            ? "public"
            : policy[0] === requireAdmin
              ? "admin"
              : "user",
        ].join(" "),
      );
    }
  const mounted = (await screens()).routes.filter((r) => r.method !== "ALL");
  assert.deepEqual(
    new Set(mounted.map((r) => r.method + " " + r.path)),
    new Set([...actual].map((row) => row.slice(0, row.lastIndexOf(" ")))),
  );
  assert.deepEqual(
    actual,
    new Set([
      "GET /api/app/customer/licensesWithCredits user",
      "GET /api/app/customer/credits user",
      "GET /api/app/customer/creditHistory user",
      "GET /api/app/customer/billingProviders user",
      "POST /api/app/customer/stripePortalUrl user",
      "POST /api/app/customer/rotateAccountKey user",
      "POST /api/app/customer/issueAccountKey user",
      "POST /api/app/customer/deleteAccountKey user",
      "GET /api/app/admin/stats/get admin",
      "GET /api/app/admin/devices/list admin",
      "GET /api/app/admin/devices/forLicense admin",
      "GET /api/app/admin/customers/list admin",
      "POST /api/app/admin/customers/updateEmail admin",
      "POST /api/app/admin/customers/grant admin",
      "POST /api/app/admin/customers/addCredits admin",
      "POST /api/app/admin/customers/refund admin",
      "GET /api/app/download/getLatestUrl public",
      "POST /api/app/download/recordDownload public",
    ]),
  );
});

test("changes require same Origin and validate the SuperJSON input before doing work", async () => {
  const app = await screens();
  for (const origin of [
    undefined,
    "https://other.example",
    "http://localhost",
  ]) {
    const response = await app.request("/api/app/download/recordDownload", {
      method: "POST",
      headers: {
        "content-type": "application/json",
        ...(origin ? { origin } : {}),
      },
      body: JSON.stringify({ json: { email: "invalid" } }),
    });
    const allowed = origin === "http://localhost";
    assert.equal(response.status, allowed ? 400 : 403);
    const { error } = (await response.json()) as {
      error: { code: string; issues?: unknown[] };
    };
    assert.equal(error.code, allowed ? "BAD_REQUEST" : "FORBIDDEN");
    if (allowed) assert.ok(error.issues?.length);
  }
});

test("the method guard handles unsupported methods before sign-in or input validation", async () => {
  const { guardMethods } = await import("../workers/method-not-allowed");
  const app = await screens();
  guardMethods(app);
  for (const [path, allow] of [
    ["/api/app/admin/stats/get", "GET, HEAD, OPTIONS"],
    ["/api/app/customer/deleteAccountKey", "OPTIONS, POST"],
    ["/api/app/download/recordDownload", "OPTIONS, POST"],
  ]) {
    const preflight = await app.request(path, { method: "OPTIONS" });
    assert.equal(preflight.status, 204);
    assert.equal(preflight.headers.get("Allow"), allow);
    assert.equal((await app.request(path, { method: "PUT" })).status, 405);
  }
  assert.equal((await app.request("/api/app/admin/unknown")).status, 404);
});
