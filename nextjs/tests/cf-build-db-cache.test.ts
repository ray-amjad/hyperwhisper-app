import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import { edgeCache, expirePage } from "../workers/middleware/edge-cache";
import { internationalize } from "../workers/middleware/i18n";

const origin = "https://example.test";

function setup(t: TestContext) {
  let now = 100000;
  t.mock.method(Date, "now", () => now);
  const copies = new Map<string, Response>();
  const calls = { reads: 0, writes: 0 };
  const pending: Promise<unknown>[] = [];
  const ctx = {
    waitUntil: (work: Promise<unknown>) => pending.push(work),
  } as unknown as ExecutionContext;
  Object.assign(globalThis, {
    __BUILD_ID__: "first",
    caches: {
      default: {
        async match(key: Request) {
          calls.reads++;
          return copies.get(key.url)?.clone();
        },
        async put(key: Request, res: Response) {
          calls.writes++;
          copies.set(key.url, res);
        },
        async delete(key: Request) {
          return copies.delete(key.url);
        },
      },
    },
  });
  let renders = 0;
  async function get(path: string, init?: RequestInit, result?: ResponseInit) {
    const response = await edgeCache(
      new Request(origin + path, init),
      ctx,
      async () => {
        renders++;
        return new Response(String(renders), result);
      },
    );
    assert.equal(response.headers.has("x-rendered-at"), false);
    await Promise.all(pending.splice(0));
    return response;
  }
  return {
    get,
    copies,
    calls,
    advance: (seconds: number) => {
      now += seconds * 1000;
    },
  };
}

for (const path of [
  "/en",
  "/ar",
  "/ja/download",
  "/ar/legal/privacy-policy",
  "/docs",
  "/docs/models",
  "/docs-md/models",
  "/docs/llms-full.txt",
  "/docs/sitemap.xml",
  "/robots.txt",
  "/sitemap.xml",
  "/en/blog",
  "/en/blog/post",
  "/en/latency",
  "/en/choosing-a-model",
]) {
  test(path + " expires at 60 seconds", async (t) => {
    const { get, advance, copies } = setup(t);
    const first = await get(path);
    assert.equal(await first.text(), "1");
    assert.equal(copies.size, 1);
    const copy = copies.get(origin + path + "?build=first");
    assert.equal(copy?.headers.get("cache-control"), "public, max-age=60");
    advance(59);
    const hit = await get(path);
    assert.equal(await hit.text(), "1");
    for (const response of [first, hit]) {
      // A downstream cache must not start another minute on a hit.
      assert.equal(
        response.headers.get("cache-control"),
        "public, max-age=0, must-revalidate",
      );
    }
    advance(1);
    assert.equal(await (await get(path)).text(), "2");
    assert.equal(await (await get(path)).text(), "2");
  });
}

test("encoded blog slugs cannot retain a separate copy after publication", async (t) => {
  const { get, copies } = setup(t);
  const path = "/en/blog/%70ost";
  const first = await get(path);
  assert.equal(await first.text(), "1");
  assert.match(first.headers.get("cache-control") ?? "", /no-store/);
  assert.equal(await (await get(path)).text(), "2");
  assert.equal(copies.size, 0);
});

test("a failed refresh never serves the expired blog or caches an error", async (t) => {
  const { get, advance } = setup(t);
  const path = "/en/blog";
  assert.equal((await get(path, {}, { status: 500 })).status, 500);
  assert.equal(await (await get(path)).text(), "2");
  advance(60);
  assert.equal((await get(path, {}, { status: 500 })).status, 500);
  assert.equal(await (await get(path)).text(), "4");
});

test("invalidation and a different build both force a fresh render", async (t) => {
  const { get } = setup(t);
  assert.equal(await (await get("/en/blog")).text(), "1");
  assert.equal(await expirePage(new URL("/en/blog", origin)), true);
  assert.equal(await (await get("/en/blog")).text(), "2");
  Object.assign(globalThis, { __BUILD_ID__: "second" });
  assert.equal(await (await get("/en/blog")).text(), "3");
});

test("private requests, data loads, unknown queries and cookies never read or replace a public copy", async (t) => {
  const { get, copies, calls } = setup(t);
  assert.equal(await (await get("/en")).text(), "1");
  for (const [path, init] of [
    ["/en", { method: "HEAD" }],
    ["/en", { method: "POST" }],
    ["/en", { headers: { cookie: "better-auth.session_token=x" } }],
    ["/en", { headers: { cookie: "__Secure-better-auth.session_token=x" } }],
    ["/en", { headers: { cookie: "NEXT_LOCALE=de" } }],
    ["/en", { headers: { cookie: "other=1" } }],
    ["/en", { headers: { authorization: "Bearer value" } }],
    ["/en?unknown=yes"],
    ["/en?key=example"],
    ["/en?license_key=example"],
    ["/en?id=example"],
    ["/en/purchase-success?session_id=example"],
    ["/en.data"],
    ["/docs/models.data"],
    ["/en/credits?license_key=example"],
    ["/en/credits"],
    ["/en/checkout"],
    ["/en/user/dashboard"],
    ["/en/user/sign-in"],
    ["/de/blog"],
  ] as [string, RequestInit?][]) {
    const response = await get(path, init, {
      headers: { "cache-control": "public" },
    });
    assert.notEqual(await response.text(), "1", path);
    assert.match(
      response.headers.get("cache-control") ?? "",
      /private, .*no-store/,
      path,
    );
  }
  assert.deepEqual(calls, { reads: 1, writes: 1 });
  assert.equal(copies.size, 1);
  assert.equal(await (await get("/en")).text(), "1");
});

test("a render can veto public caching even on an allowed path", async (t) => {
  const { get, copies } = setup(t);
  for (const headers of [
    { "set-cookie": "x=1" },
    { "cache-control": "private" },
    { "cache-control": "no-store" },
    { "cache-control": "no-cache" },
    { vary: "Accept-Encoding, Cookie" },
    { vary: "Authorization" },
    { vary: "*" },
  ] as HeadersInit[]) {
    const response = await get("/en", {}, { headers });
    assert.equal(copies.size, 0);
    assert.match(response.headers.get("cache-control") ?? "", /no-store/);
  }
});

test("client data requests follow the destination locale and English-only cookie rules", () => {
  for (const path of ["/en/blog", "/en/blog/post", "/ar"]) {
    const headers = new Headers();
    internationalize(
      new Request(origin + path + ".data?_routes=routes%2Flocale", {
        headers: { "sec-fetch-dest": "empty", cookie: "NEXT_LOCALE=de" },
      }),
      headers,
    );
    assert.equal(
      headers.get("set-cookie"),
      path === "/ar" ? "NEXT_LOCALE=ar; Path=/; SameSite=lax" : null,
    );
    assert.ok(headers.get("link")?.includes(origin + path + ">"));
    assert.ok(!headers.get("link")?.includes(".data"));
  }
});

test("failed cache reads, writes and eviction leave origin responses available", async (t) => {
  const { get } = setup(t);
  const unavailable = async () => { throw new Error("cache unavailable"); };
  Object.assign(globalThis, {
    caches: { default: { match: unavailable, put: unavailable, delete: unavailable } },
  });
  assert.equal(await (await get("/en/blog")).text(), "1");
  assert.equal(await (await get("/en/blog")).text(), "2");
  assert.equal(await expirePage(new URL("/en/blog", origin)), false);
  Object.assign(globalThis, { caches: undefined });
  assert.equal(await (await get("/en/blog")).text(), "3");
});

test("publication evicts canonical pages on either production host and preserves local origins", async (t) => {
  const { copies } = setup(t);
  for (const host of [
    "https://hyperwhisper.com",
    "http://www.hyperwhisper.com",
    "https://www.hyperwhisper.com",
    "http://localhost:8791",
  ]) {
    const canonical = host.includes("localhost") ? host : "https://www.hyperwhisper.com";
    for (const path of ["/en/blog/post", "/en/blog", "/sitemap.xml"]) {
      copies.set(canonical + path + "?build=first", new Response("old"));
      assert.equal(await expirePage(new URL(path, host)), true, host + path);
      assert.equal(copies.size, 0);
    }
  }
});

test("article data neither reads an existing copy nor writes a new one", async (t) => {
  const { copies, get } = setup(t);
  const path = "/en/blog/post.data";
  copies.set(origin + path + "?build=first", new Response("old"));
  assert.equal(await (await get(path)).text(), "1");
  copies.clear();
  assert.equal(await (await get(path)).text(), "2");
  assert.equal(copies.size, 0);
});
