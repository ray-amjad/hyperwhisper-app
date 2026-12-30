import assert from "node:assert/strict";
import test from "node:test";
import { localeResponse } from "./locale-response";

function runsProxy(path: string) {
  const response = localeResponse(new Request("https://example.test" + path));
  return response.headers.has("link") || response.headers.has("location");
}

const SKIPPED =
  "/docs /docs/ /docs/a /docs/a/b /docs/models.md /api /api/x /models /models/x";
const INTERNAL = "/_next/static/x /favicon.ico";
const PROXIED =
  "/docsx /docs-foo /docs-md/models /apix /api-docs /modelsx /_nextx /_mintlify/x /mintlify-assets/a/b";
const CONTROLS = "/ /en /en/docs";

test("/docs, /api, /models, /_next and their subpaths skip the proxy", () => {
  for (const path of `${SKIPPED} ${INTERNAL}`.split(" ")) {
    assert.equal(runsProxy(path), false, `${path} should skip the proxy`);
  }
});

test("paths that only start with an excluded name run the proxy", () => {
  for (const path of `${PROXIED} ${CONTROLS}`.split(" ")) {
    assert.equal(runsProxy(path), true, `${path} should run the proxy`);
  }
});
