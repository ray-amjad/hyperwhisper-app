import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import { edgeCache, expirePage } from "../workers/middleware/edge-cache";
import { internationalize } from "../workers/middleware/i18n";

const origin = "https://example.test";

function setup(t: TestContext) {
  let now = 100000;
  t.mock.method(Date, "now", () => now);
  const copies = new Map<string, Response>();
  const pending: Promise<unknown>[] = [];
  const ctx = {
    waitUntil: (work: Promise<unknown>) => pending.push(work),
  } as unknown as ExecutionContext;
  Object.assign(globalThis, {
    __BUILD_ID__: "first",
    caches: {
      default: {
        async match(key: Request) {
          return copies.get(key.url)?.clone();
        },
        async put(key: Request, res: Response) {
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
    advance: (seconds: number) => {
      now += seconds * 1000;
    },
  };
}

for (const [path, lifetime] of [
  ["/en", 31536000],
  ["/ar", 31536000],
  ["/ja/download", 31536000],
  ["/ar/legal/privacy-policy", 31536000],
  ["/docs", 31536000],
  ["/docs/models", 31536000],
  ["/docs-md/models", 31536000],
  ["/docs/llms-full.txt", 31536000],
  ["/docs/sitemap.xml", 31536000],
  ["/robots.txt", 31536000],
  ["/sitemap.xml", 60],
  ["/en/blog", 60],
  ["/en/blog/post", 60],
  ["/en/latency", 3600],
  ["/en/choosing-a-model", 3600],
] as const) {
  test(
    path +
      " renders on first request and refreshes stale data in the background",
    async (t) => {
      const { get, advance, copies } = setup(t);
      const first = await get(path);
      assert.equal(await first.text(), "1");
      assert.equal(copies.size, 1);
      advance(lifetime - 1);
      assert.equal(await (await get(path)).text(), "1");
      advance(1);
      const stale = await get(path);
      assert.equal(await stale.text(), "1");
      assert.equal(
        stale.headers.get("cache-control"),
        first.headers.get("cache-control"),
      );
      assert.equal(await (await get(path)).text(), "2");
    },
  );
}

test("encoded blog slugs cannot retain a separate copy after publication", async (t) => {
  const { get, copies } = setup(t);
  const path = "/en/blog/%70ost";
  const first = await get(path);
  assert.equal(await first.text(), "1");
  assert.equal(first.headers.get("cache-control"), "s-maxage=60, stale-while-revalidate=31535940");
  assert.equal(await (await get(path)).text(), "2");
  assert.equal(copies.size, 0);
});

test("a failed refresh preserves the last good render for at most a day", async (t) => {
  const { get, advance } = setup(t);
  const path = "/en/blog";
  assert.equal((await get(path, {}, { status: 500 })).status, 500);
  assert.equal(await (await get(path)).text(), "2");
  advance(60);
  assert.equal(await (await get(path, {}, { status: 500 })).text(), "2");
  advance(86399);
  assert.equal(await (await get(path, {}, { status: 500 })).text(), "2");
  advance(1);
  assert.equal((await get(path, {}, { status: 500 })).status, 500);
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
  const { get, copies } = setup(t);
  await get("/en", {}, { headers: { "set-cookie": "x=1" } });
  assert.equal(copies.size, 0);
  await get("/en");
  for (const init of [
    { method: "HEAD" },
    { method: "POST" },
    { headers: { cookie: "better-auth.session_token=x" } },
    { headers: { cookie: "__Secure-better-auth.session_token=x" } },
    { headers: { authorization: "Bearer value" } },
  ] as RequestInit[]) {
    assert.notEqual(await (await get("/en", init)).text(), "2");
  }
  for (const path of [
    "/en?unknown=yes",
    "/en.data",
    "/docs/models.data",
    "/en/credits",
    "/en/checkout",
    "/en/user/dashboard",
    "/de/blog",
  ])
    await get(path);
  assert.equal(copies.size, 1);
  assert.equal(await (await get("/en")).text(), "2");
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
