// Visiting English-only pages must leave the preferred language alone.
import assert from "node:assert/strict";
import test from "node:test";

import { localeResponse } from "./locale-response";
import { locales } from "../src/i18n/locales";

const ORIGIN = "https://www.hyperwhisper.com";
const ENGLISH_ONLY_PATHS = [
  "/en/latency",
  "/en/latency/",
  "/en/choosing-a-model",
  "/en/blog",
  "/en/blog/some-post",
];

function request(path: string, cookie = "NEXT_LOCALE=de") {
  return new Request(new URL(path, ORIGIN), {
    headers: { cookie, "sec-fetch-dest": "document" },
  });
}

function localeCookies(response: Response) {
  return response.headers
    .getSetCookie()
    .filter((cookie) => cookie.startsWith("NEXT_LOCALE="));
}

function assertNoLocaleCookieAnywhere(response: Response) {
  assert.deepEqual(localeCookies(response), []);
  assert.doesNotMatch(response.headers.get("set-cookie") ?? "", /NEXT_LOCALE=/);
}

for (const path of ENGLISH_ONLY_PATHS) {
  test(`${path} never writes NEXT_LOCALE`, async () => {
    const response = await localeResponse(request(path));

    assertNoLocaleCookieAnywhere(response);
  });

  test(`${path}: a later cookies.set does not bring NEXT_LOCALE back`, async () => {
    const response = await localeResponse(request(path));

    response.headers.append("Set-Cookie", "other=1");

    assertNoLocaleCookieAnywhere(response);
    assert.ok(
      response.headers.getSetCookie().some((c) => c.startsWith("other=1")),
    );
  });

  test(`${path}: keeps the complete alternate language header`, () => {
    const response = localeResponse(request(path));
    assert.equal(response.status, 200);
    const suffix = path.slice(3);
    const links = [...locales, "x-default"].map(lang =>
      `<${ORIGIN}${lang === "x-default" ? "" : "/" + lang}${suffix}>; rel="alternate"; hreflang="${lang}"`);
    assert.equal(response.headers.get("link"), links.join(", "));
  });

  test(`${path}: client data requests also preserve the language`, () => {
    assertNoLocaleCookieAnywhere(localeResponse(request(path + ".data")));
  });
}

test("a translated page and its data URL set the same site-wide cookie", () => {
  for (const suffix of ["", ".data?_routes=routes/marketing/download"]) {
    assert.deepEqual(localeCookies(localeResponse(request("/en/download" + suffix))),
      ["NEXT_LOCALE=en; Path=/; SameSite=lax"]);
  }
});

test("control: /en/download still syncs NEXT_LOCALE to en", async () => {
  const response = await localeResponse(request("/en/download"));

  assert.equal(localeCookies(response).length, 1);
  assert.match(localeCookies(response)[0], /^NEXT_LOCALE=en;/);
  assert.equal(response.headers.get("set-cookie"), "NEXT_LOCALE=en; Path=/; SameSite=lax");
});

test("control: a path that only starts like one is not treated as English-only", async () => {
  const response = await localeResponse(request("/en/latency-report"));

  assert.match(localeCookies(response)[0] ?? "", /^NEXT_LOCALE=en;/);
});

test("control: / with NEXT_LOCALE=de still redirects to /de", async () => {
  const response = await localeResponse(request("/"));

  assert.equal(response.status, 307);
  assert.equal(new URL(response.headers.get("location")!, ORIGIN).pathname, "/de");
});

test("data redirects use the page URL without router parameters", () => {
  for (const [path, location] of [
    ["/_.data", "/de"],
    ["/EN/support.data?a=1", "/en/support?a=1"],
    ["/blog.data", "/en/blog"],
    ["/en/user.data", "/en/user/sign-in?returnTo=%2Fen%2Fuser"],
    ["/de/user/devices.data", "/de/user/sign-in?returnTo=%2Fde%2Fuser%2Fdevices"],
  ]) {
    const url = new URL(path, ORIGIN);
    url.searchParams.set("_routes", "routes/locale");
    assert.equal(localeResponse(request(url.pathname + url.search)).headers.get("location"), location);
  }
});
