/**
 * The docs are pages of this app now. #2636: the old /docs rewrites to
 * Mintlify were external, so a signed-in visitor's session cookie went to a
 * third party with every docs request. No rewrite or redirect may point off
 * this site again.
 */
import assert from "node:assert/strict";
import { existsSync } from "node:fs";
import test from "node:test";

import {
  docsMarkdownRewrites as rewrites,
  docsRedirects,
} from "../config/docs.mjs";
import { blogLinkRedirects, blogPostRedirects } from "../config/redirects.mjs";
import { rewriteRequest } from "../workers/middleware/redirects";

const redirects = [
  ...docsRedirects,
  ...blogLinkRedirects,
  ...blogPostRedirects,
];

test("#2636: no rewrite sends a request to another origin", async () => {
  for (const rule of rewrites) {
    assert.ok(
      rule.destination.startsWith("/"),
      `${rule.source} -> ${rule.destination} leaves the site`,
    );
  }
});

test("no redirect or rewrite names Mintlify", async () => {
  for (const rule of [...rewrites, ...redirects]) {
    assert.doesNotMatch(rule.destination, /mintlify/i, rule.source);
  }
  assert.equal(
    existsSync(new URL("../config/mintlify-rewrites.mjs", import.meta.url)),
    false,
  );
});

function rewrite(pathname: string): string | undefined {
  const request = new Request("https://example.test" + pathname);
  const target = new URL(rewriteRequest(request).url);
  assert.equal(target.origin, "https://example.test");
  return target.pathname === pathname ? undefined : target.pathname;
}

test("a page's .md URL reaches its Markdown twin", () => {
  assert.equal(rewrite("/docs.md"), "/docs-md");
  assert.equal(rewrite("/docs/models.md"), "/docs-md/models");
  assert.equal(rewrite("/docs/windows/faq.md"), "/docs-md/windows/faq");
  assert.equal(
    rewrite("/docs/api-reference/local-api/overview.md"),
    "/docs-md/api-reference/local-api/overview",
  );
});

test("control: pages and other files are not rewritten", () => {
  for (const path of [
    "/docs",
    "/docs/models",
    "/docs/llms.txt",
    "/docs/sitemap.xml",
    "/docs/api-reference/local-api/openapi.yaml",
    "/en/docs.md",
  ]) {
    assert.equal(rewrite(path), undefined, path);
  }
});
