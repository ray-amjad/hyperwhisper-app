/**
 * #843: test cache policy, localized HTML and the data used to hydrate it
 * against the built Worker with disposable bindings. Run after npm run cf:build.
 */
import assert from "node:assert/strict";
import { withWorker } from "./http/worker.mjs";
import { fakeServices } from "./http/outbound.mjs";
import { existsSync } from "node:fs";
import { createServer } from "node:net";
import path from "node:path";
import { test } from "node:test";

const ROOT = path.join(__dirname, "..");
const HAS_BUILD = existsSync(
  path.join(ROOT, "build", "server", "wrangler.json"),
);
const skip = HAS_BUILD ? false : "run npm run cf:build first";

// The 8 marketing routes the issue names, plus /linux. /credits is left out: it reads
// searchParams, so it stays dynamic.
const MARKETING = [
  "",
  "/download",
  "/support",
  "/open-source",
  "/linux",
  "/older-versions",
  "/purchase-success",
  "/legal/privacy-policy",
  "/legal/terms-of-service",
  "/legal/refund-policy",
];

const ACCOUNT = [
  "/credits",
  "/checkout",
  "/user/sign-in",
  "/customer/sign-in",
  "/customer",
];

function freePort(): Promise<number> {
  return new Promise((resolve, reject) => {
    const probe = createServer();

    probe.once("error", reject);
    probe.listen(0, "127.0.0.1", () => {
      const address = probe.address();
      const port = typeof address === "object" && address ? address.port : 0;

      probe.close(() => resolve(port));
    });
  });
}

test("static and private routes on the built Worker", { skip }, async (t) => {
  const services = fakeServices();
  await withWorker(
    ROOT,
    await freePort(),
    services.outbound,
    async ({ origin: base }: { origin: string }) => {
      async function get(route: string) {
        const response = await fetch(`${base}${route}`, {
          redirect: "manual",
          headers: { "accept-language": "en" },
        });

        return {
          status: response.status,
          cacheControl: response.headers.get("cache-control") ?? "",
          body: await response.text(),
        };
      }

      for (const route of MARKETING) {
        await t.test(
          `/en${route} is server-rendered and publicly cacheable`,
          async () => {
            const { status, body, cacheControl } = await get(`/en${route}`);

            assert.equal(status, 200);
            assert.match(body, /<main\b/);
            assert.equal(cacheControl, "public, max-age=0, must-revalidate");
            assert.doesNotMatch(cacheControl, /private|no-store/, cacheControl);
          },
        );
      }

      for (const route of ACCOUNT) {
        await t.test(
          `/en${route} stays private, no-cache, no-store`,
          async () => {
            const { cacheControl } = await get(`/en${route}`);

            assert.match(
              cacheControl,
              /private, no-cache, no-store/,
              cacheControl,
            );
          },
        );
      }

      await t.test(
        "a deep localized page states its own lang, canonical and 41 hreflang links",
        async () => {
          // The hreflang map used to come from the proxy's x-pathname header in the
          // [locale] layout; the page states it now. Deep path on purpose (#816).
          const { status, body } = await get("/de/legal/refund-policy");
          const url = "https://www.hyperwhisper.com/de/legal/refund-policy";

          assert.equal(status, 200);
          assert.match(body, /<html[^>]*\blang="de"/);
          assert.match(body, /<html[^>]*\bdir="ltr"/);
          assert.ok(
            body.includes(`<link rel="canonical" href="${url}"/>`),
            "canonical",
          );
          assert.ok(
            body.includes(`<meta property="og:url" content="${url}"/>`),
            "og:url",
          );
          // The page's own title and description reach the head with its path fields.
          assert.match(body, /<title>Refund Policy - HyperWhisper<\/title>/);
          assert.match(
            body,
            /<meta name="description" content="HyperWhisper refund policy for/,
          );
          assert.match(body, /<meta property="og:image"/);
          // The client provider must hydrate with the same locale: Providers writes its
          // useLocale() back onto <html lang>, and an "en" here turned lang="de" into
          // lang="en" after hydration (#843).
          // The initial data stream is a table. Object keys and values point to
          // entries by index, so inspect the locale loader's own serialized fields.
          const chunks = [
            ...body.matchAll(
              /streamController\.enqueue\(("(?:[^"\\]|\\.)*")\)/g,
            ),
          ];
          const table = JSON.parse(
            chunks
              .map((match) => JSON.parse(match[1]))
              .join("")
              .split("\n")[0],
          );
          const field = (row: Record<string, number>, key: string) =>
            table[row["_" + table.indexOf(key)]];
          const layout = field(field(table[0], "loaderData"), "routes/locale");
          assert.equal(field(layout, "locale"), "de");
          assert.ok(field(layout, "messages"));

          const hreflangs = Array.from(
            body.matchAll(
              /<link rel="alternate" href="([^"]+)" hrefLang="([^"]+)"/g,
            ),
          );

          assert.equal(hreflangs.length, 41);
          for (const [, href, lang] of hreflangs) {
            const locale = lang === "x-default" ? "en" : lang;

            assert.equal(
              href,
              `https://www.hyperwhisper.com/${locale}/legal/refund-policy`,
            );
          }
        },
      );

      await t.test(
        "a right-to-left locale's home page is served dir=rtl",
        async () => {
          const { status, body } = await get("/ar");

          assert.equal(status, 200);
          assert.match(body, /<html[^>]*\blang="ar"/);
          assert.match(body, /<html[^>]*\bdir="rtl"/);
          assert.match(
            body,
            /href="https:\/\/www.hyperwhisper.com\/en" hrefLang="x-default"/,
          );
        },
      );

      await t.test(
        "an unmatched URL is a server-rendered 404 in its locale",
        async () => {
          const { status, body } = await get("/de/zzz");

          assert.equal(status, 404);
          assert.match(body, /<html[^>]*\blang="de"/);
          assert.match(body, /<nav/);
          assert.match(body, /<meta name="robots" content="noindex"\/>/);
        },
      );

      await t.test(
        "a non-locale first segment is a 404, not a 500",
        async () => {
          // Locale middleware skips dotted paths (#1853).
          const { status } = await get("/favicon.icox");

          assert.equal(status, 404);
        },
      );

      await t.test(
        "the root icon paths browsers ask for are served, not 404",
        async () => {
          // Browsers and iOS request these whatever the <link rel=icon> tags say.
          for (const [route, type] of [
            ["/favicon.ico", /^image\/(x-icon|vnd\.microsoft\.icon)/],
            ["/apple-touch-icon.png", /^image\/png/],
            ["/apple-touch-icon-precomposed.png", /^image\/png/],
          ] as const) {
            const res = await fetch(base + route, { redirect: "manual" });

            assert.equal(res.status, 200, route);
            assert.match(res.headers.get("content-type") ?? "", type, route);
          }
        },
      );

      await t.test(
        "docs HTML contains the article in reading order even without JavaScript",
        async () => {
          for (const route of [
            "/docs",
            "/docs/support",
            "/docs/models",
            "/docs/api-reference/list-models",
          ]) {
            const { status, cacheControl, body } = await get(route);
            assert.equal(status, 200, route);
            assert.equal(cacheControl, "public, max-age=0, must-revalidate");
            assert.ok(
              body.includes(
                `rel="alternate" type="text/markdown" href="https://www.hyperwhisper.com${route}.md"`,
              ),
            );
            assert.match(
              body,
              /class="docs-body">(?:<!--.*?-->)*<(?:p|h[1-6]|section|div|ul)\b/,
            );
            assert.doesNotMatch(body, /<div hidden id="S:/);
          }
        },
      );
      await t.test("Markdown paths match static slugs literally", async () => {
        for (const route of [
          "/docs/%6dodels.md",
          "/docs/%69ndex.md",
          "/docs/windows%2Ffaq.md",
        ]) {
          const { status, body } = await get(route);
          assert.equal(status, 404, route);
          assert.match(body, /<meta name="robots" content="noindex"/, route);
        }
      });
      await t.test("blog slugs accept encoded letters but reject slashes", async () => {
        const slug = "video-transcription-software";
        assert.equal((await get("/en/blog/%76ideo-transcription-software")).status, 200);
        for (const route of [`/en/blog/%2F${slug}`, `/en/blog/${slug}%2F`]) {
          const { status, body } = await get(route);
          assert.equal(status, 404, route);
          assert.match(body, /<meta name="robots" content="noindex"/, route);
        }
      });
      await t.test("encoded unmatched documents preload the navbar icon", async () => {
        for (const route of ["/api/%6eope", "/models/%6eope", "/de/%73upport.html"]) {
          const response = await fetch(base + route, { redirect: "manual" });
          assert.equal(response.status, 404, route);
          assert.equal(
            response.headers.get("link"),
            '</icon/128.png>; rel=preload; as="image"',
            route,
          );
          await response.body?.cancel();
        }
      });
      services.check();
    },
  );
});
