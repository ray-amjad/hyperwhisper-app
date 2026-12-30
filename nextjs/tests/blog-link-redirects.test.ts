import assert from "node:assert/strict";
import test from "node:test";

import { configuredRedirect } from "../workers/middleware/redirects";
import {
  blogLinkRedirects,
  blogPostRedirects,
  localeParam,
} from "../config/redirects.mjs";
import { localeCodes } from "../src/i18n/locale-codes.mjs";
import { locales } from "../src/i18n/locales";

function follow(path: string) {
  const hops: Array<{ to: string; statusCode: number }> = [];
  let url = new URL(path, "https://example.test");
  for (let i = 0; i < 5; i++) {
    const response = configuredRedirect(url);
    if (!response) return hops;
    const to = response.headers.get("location");
    assert.ok(to);
    hops.push({ to, statusCode: response.status });
    url = new URL(to, url);
  }
  assert.fail(`${path} redirects more than 5 times (loop)`);
}

function resolve(path: string) {
  const hops = follow(path);
  assert.ok(hops.length <= 1, `${path} takes at most one blog-link hop`);
  return hops[0] ?? null;
}

// Every link the issue found, plus the same families on other locales and the
// docs sub-path case.
const EXPECTED: Array<[string, string]> = [
  ["/en/legal/privacy", "/en/legal/privacy-policy"],
  ["/es/legal/privacy", "/es/legal/privacy-policy"],
  ["/zh-Hant/legal/privacy", "/zh-Hant/legal/privacy-policy"],
  ["/en/docs", "/docs"],
  ["/de/docs", "/docs"],
  ["/en/docs/quickstart", "/docs/quickstart"],
  ["/en/docs/a/b", "/docs/a/b"],
  ["/en/pricing", "/en#cloud"],
  ["/hi/pricing", "/hi#cloud"],
];

// Must never redirect: the real targets (no loop), top-level paths that look
// like the families, an unknown locale, and longer paths under the families.
const UNTOUCHED = [
  "/docs",
  "/docs/quickstart",
  "/en/legal/privacy-policy",
  "/en",
  "/en/legal/terms",
  "/legal/privacy",
  "/pricing",
  "/xx/legal/privacy",
  "/xx/docs",
  "/xx/pricing",
  "/api/docs",
  "/en/pricing/extra",
  "/en/legal/privacy/extra",
  "/en/docsx",
  "/en/pricingx",
  "/en/blog/best-dictation-software",
  "/en/blog/best-voice-to-text-app",
  "/en/blog/dictation-not-working-on-mac",
  "/en/blog/medical-voice-recognition",
  "/en/blog/most-accurate-dictation-software",
  "/en/blog/deposition-transcription",
  "/en/blog/coding-by-voice",
  "/en/blog/video-transcription-software",
  "/en/blog/video-audio-transcription",
];

test("the 3 rules are exactly the ones the issue proposes, all permanent", () => {
  assert.deepEqual(
    blogLinkRedirects.map(({ source, destination, permanent }) => [
      source,
      destination,
      permanent,
    ]),
    [
      [`/${localeParam}/legal/privacy`, "/:locale/legal/privacy-policy", true],
      [`/${localeParam}/docs/:path*`, "/docs/:path*", true],
      [`/${localeParam}/pricing`, "/:locale#cloud", true],
    ],
  );
});

test(":locale is built from the one locale list, every code and nothing else", () => {
  // locales.ts re-exports the same array, so the app and the redirects cannot drift.
  assert.equal(locales, localeCodes);
  assert.equal(locales.length, 40);
  const inner = /^:locale\((.*)\)$/.exec(localeParam)?.[1];
  assert.deepEqual(inner?.split("|"), [...locales]);
});

test("the Worker serves all three rules for every locale and preserves queries", () => {
  for (const locale of locales) {
    for (const [from, to] of [["legal/privacy", "/" + locale + "/legal/privacy-policy"], ["docs", "/docs"], ["pricing", "/" + locale + "#cloud"]]) {
      assert.deepEqual(follow("/" + locale + "/" + from + "?a=1&a=2"), [
        { to: to.replace(/(?=#|$)/, "?a=1&a=2"), statusCode: 308 },
      ]);
    }
  }
});

test("each blog link family redirects to the real page", async () => {
  for (const [from, to] of EXPECTED) {
    const hit = resolve(from);
    assert.ok(hit, `${from} should redirect`);
    assert.equal(hit.to, to, `${from} -> ${to}`);
    assert.equal(hit.statusCode, 308, `${from} is a 308`);
  }
});

test("a trailing slash still reaches the same target", async () => {
  // The trailing slash rule first 308s /x/ to /x, then the
  // blog-link rule applies.
  for (const [from, to] of [
    ["/en/legal/privacy/", "/en/legal/privacy-policy"],
    ["/en/docs/", "/docs"],
    ["/en/pricing/", "/en#cloud"],
  ]) {
    const hops = follow(from);
    assert.equal(hops.at(-1)?.to, to, `${from} ends at ${to}`);
  }
});

test("/docs, the real targets and other paths are never redirected", async () => {
  for (const path of UNTOUCHED) {
    assert.equal(resolve(path), null, `${path} must not redirect`);
  }
});

test("no target is itself a redirect source (no loop)", async () => {
  for (const [, to] of EXPECTED) {
    const pathOnly = to.split("#")[0];
    assert.deepEqual(follow(pathOnly), [], `${pathOnly} must not redirect again`);
  }
});

test("good-dictation-software 308s onto the umbrella post", async () => {
  assert.deepEqual(
    blogPostRedirects.map(({ source, destination, permanent }) => [
      source,
      destination,
      permanent,
    ]),
    [
      [
        "/en/blog/good-dictation-software",
        "/en/blog/best-dictation-software",
        true,
      ],
      [
        "/en/blog/dictation-mac-not-working",
        "/en/blog/dictation-not-working-on-mac",
        true,
      ],
      [
        "/en/blog/medical-voice-recognition-software",
        "/en/blog/medical-voice-recognition",
        true,
      ],
    ],
  );
  const hit = resolve("/en/blog/good-dictation-software");
  assert.ok(hit);
  assert.equal(hit.to, "/en/blog/best-dictation-software");
  assert.equal(hit.statusCode, 308);
  const hops = follow("/en/blog/good-dictation-software/");
  assert.equal(hops.at(-1)?.to, "/en/blog/best-dictation-software");
  assert.deepEqual(
    follow("/en/blog/best-dictation-software"),
    [],
    "canonical umbrella must not redirect again",
  );
});

test("dictation-mac-not-working 308s onto the troubleshooting post", async () => {
  const hit = resolve("/en/blog/dictation-mac-not-working");
  assert.ok(hit);
  assert.equal(hit.to, "/en/blog/dictation-not-working-on-mac");
  assert.equal(hit.statusCode, 308);
  const hops = follow("/en/blog/dictation-mac-not-working/");
  assert.equal(hops.at(-1)?.to, "/en/blog/dictation-not-working-on-mac");
  assert.deepEqual(
    follow("/en/blog/dictation-not-working-on-mac"),
    [],
    "canonical troubleshooting post must not redirect again",
  );
});

test("medical-voice-recognition-software 308s onto the medical voice recognition post", async () => {
  const hit = resolve("/en/blog/medical-voice-recognition-software");
  assert.ok(hit);
  assert.equal(hit.to, "/en/blog/medical-voice-recognition");
  assert.equal(hit.statusCode, 308);
  const hops = follow("/en/blog/medical-voice-recognition-software/");
  assert.equal(hops.at(-1)?.to, "/en/blog/medical-voice-recognition");
  assert.deepEqual(
    follow("/en/blog/medical-voice-recognition"),
    [],
    "canonical medical voice recognition post must not redirect again",
  );
});

test("batch 16 slugs are live URLs, not 308s", async () => {
  for (const slug of [
    "most-accurate-dictation-software",
    "deposition-transcription",
    "coding-by-voice",
  ]) {
    const path = `/en/blog/${slug}`;
    assert.equal(
      resolve(path),
      null,
      `${path} must not 308 onto another post`,
    );
    const hops = follow(`${path}/`);
    assert.ok(
      hops.length === 0 || hops.at(-1)?.to === path,
      `${path} trailing slash may strip, but must not hop onto another post`,
    );
  }
});

test("batch 17 slugs are live URLs, not 308s", async () => {
  for (const slug of [
    "video-transcription-software",
    "video-audio-transcription",
    "dictation-not-working-on-mac",
  ]) {
    const path = `/en/blog/${slug}`;
    assert.equal(
      resolve(path),
      null,
      `${path} must not 308 onto another post`,
    );
    const hops = follow(`${path}/`);
    assert.ok(
      hops.length === 0 || hops.at(-1)?.to === path,
      `${path} trailing slash may strip, but must not hop onto another post`,
    );
  }
});

test("best-voice-to-text-app is a live URL, not a 308", async () => {
  assert.equal(
    resolve("/en/blog/best-voice-to-text-app"),
    null,
    "restored voice-to-text-app must not 308 onto another post",
  );
  const hops = follow("/en/blog/best-voice-to-text-app/");
  assert.ok(
    hops.length === 0 || hops.at(-1)?.to === "/en/blog/best-voice-to-text-app",
    "trailing slash may strip, but must not hop onto another post",
  );
  assert.ok(
    !hops.some((hop) => hop.to.includes("voice-recognition")),
    "must not 308 onto the voice recognition post",
  );
  assert.deepEqual(
    follow("/en/blog/best-voice-recognition-software"),
    [],
    "voice recognition page must not redirect",
  );
});

test("redirects match exact case and group repeated query fields before the fragment", () => {
  for (const path of ["/en/PRICING", "/EN/pricing", "/docs/Windows"])
    assert.equal(configuredRedirect(new URL(path, "https://example.test")), undefined);
  for (const [path, target] of [
    ["/en/pricing", "/en"],
    ["/docs/windows", "/docs/windows/faq"],
    ["/en/support/", "/en/support"],
    ["/en//support", "/en/support"],
  ]) {
    const url = new URL(path + "?a=1&b=a+b&a=%2b&empty&x=%c3%a9", "https://example.test");
    assert.equal(
      configuredRedirect(url)?.headers.get("location"),
      target + "?a=1&a=%2B&b=a%20b&empty=&x=%C3%A9" + (path === "/en/pricing" ? "#cloud" : ""),
    );
  }
});
