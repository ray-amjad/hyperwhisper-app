import assert from "node:assert/strict";
import test from "node:test";

import { securityHeaders } from "../config/security-headers.mjs";
import { moduleMock, moduleUrl } from "./module-mock";

// Node cannot load the virtual page bundle. Keep the actual Hono mounts,
// error handler, redirect decisions and response middleware in the path.
moduleMock.module(moduleUrl("../workers/react-router.ts"), {
  namedExports: {
    handlePage: async (
      request: Request,
      _env: unknown,
      _ctx: unknown,
      redirect?: Response,
    ) => {
      const path = new URL(request.url).pathname;
      if (path === "/en/error") throw new Error("render failed");
      if (path === "/en/customer")
        return Response.redirect(new URL("/en/user", request.url), 307);
      return new Response(null, {
        status: redirect ? 202 : path.endsWith("/unknown") ? 404 : 200,
      });
    },
  },
});
moduleMock.module(moduleUrl("../src/env/server.mjs"), {
  namedExports: { env: {} },
});
moduleMock.module(moduleUrl("../lib/clients/stripe.ts"), {
  namedExports: { stripe: {} },
});
moduleMock.module(moduleUrl("../lib/docs/content.ts"), { namedExports: {} });
Object.assign(globalThis, { __BUILD_ID__: "test" });

const EXPECTED: Record<string, string> = {
  "content-security-policy": "frame-ancestors 'none'",
  "x-frame-options": "DENY",
  "x-content-type-options": "nosniff",
  "referrer-policy": "strict-origin-when-cross-origin",
  "permissions-policy": "camera=(), microphone=(), geolocation=()",
};

test("the header list is exactly the 5 headers the issue proposes", () => {
  const actual = Object.fromEntries(
    securityHeaders.map(({ key, value }) => [key.toLowerCase(), value]),
  );
  assert.deepEqual(actual, EXPECTED);
});

test("the CSP sets frame-ancestors only, no script or default policy", () => {
  const csp = securityHeaders.find(
    (h) => h.key === "Content-Security-Policy",
  )?.value;
  assert.equal(csp, "frame-ancestors 'none'");
  assert.doesNotMatch(csp ?? "", /script-src|default-src/);
});

for (const [path, status, secured, method = "GET"] of [
  ["/", 307, false],
  ["/en/", 308, false],
  ["/docs/model-management", 301, false],
  ["/blog", 308, false],
  ["/en/user/dashboard", 307, false],
  ["/en/user/dashboard.data", 202, false],
  ["/en", 200, true],
  ["/en", 200, true, "HEAD"],
  ["/en/user/sign-in", 200, true],
  ["/de/credits", 200, true],
  ["/en/customer", 307, true],
  ["/en/support.data", 200, true],
  ["/api/checkout", 307, true],
  ["/api/config", 200, true],
  ["/api/license/validate", 405, true],
  ["/api/license/validate", 204, true, "OPTIONS"],
  ["/docs/unknown", 404, true],
  ["/en/unknown", 404, true],
  ["/en/error", 500, true],
] as const) {
  test(`${method} ${path} returns ${status} ${secured ? "with" : "without"} route headers`, async () => {
    const { outer } = await import("../workers/hono");
    const response = await outer.request(
      path,
      { method },
      {},
      { props: {}, waitUntil() {}, passThroughOnException() {} },
    );
    assert.equal(response.status, status);
    for (const [key, value] of Object.entries(EXPECTED))
      assert.equal(response.headers.get(key), secured ? value : null, key);
  });
}

test("locale cookies and cookie-dependent redirects stay private", async () => {
  const { outer } = await import("../workers/hono");
  for (const [path, headers] of [
    ["/de", { "accept-language": "en" }],
    ["/", { cookie: "NEXT_LOCALE=de" }],
    ["/en/user/dashboard", {}],
    ["/en/checkout/?license_key=example", {}],
  ] as const) {
    const response = await outer.request(
      path,
      { headers },
      {},
      { props: {}, waitUntil() {}, passThroughOnException() {} },
    );
    if (path === "/de")
      assert.match(response.headers.get("set-cookie") ?? "", /NEXT_LOCALE=de/);
    assert.match(
      response.headers.get("cache-control") ?? "",
      /private, .*no-store/,
      path,
    );
  }
});
