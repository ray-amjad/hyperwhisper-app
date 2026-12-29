import assert from "node:assert/strict";
import test from "node:test";

import { Hono } from "hono";
import { securityHeaders } from "../config/security-headers.mjs";
import { secureResponse } from "../workers/middleware/security";

const EXPECTED: Record<string, string> = {
  "content-security-policy": "frame-ancestors 'none'",
  "x-frame-options": "DENY",
  "x-content-type-options": "nosniff",
  "referrer-policy": "strict-origin-when-cross-origin",
  "permissions-policy": "camera=(), microphone=(), geolocation=()",
};

// The framed surfaces named in the issue, a public page, the bare root, an
// API route and a static file: every response must carry the headers.
const PATHS = [
  "/",
  "/en",
  "/en/user/sign-in",
  "/de/credits",
  "/en/customer",
  "/api/license/validate",
  "/favicon.ico",
];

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

for (const status of [200, 404, 500] as const) {
  test(`the Worker sets all five headers on ${status} responses for every route`, async () => {
    const app = new Hono().all("*", () => secureResponse(new Response(null, { status })));
    for (const path of PATHS) {
      const response = await app.request(path);
      assert.equal(response.status, status);
      for (const [key, value] of Object.entries(EXPECTED))
        assert.equal(response.headers.get(key), value, path + " " + key);
    }
  });
}
