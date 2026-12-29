import assert from "node:assert/strict";
import { readdirSync, readFileSync } from "node:fs";
import path from "node:path";
import test from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";

import { moduleMock, moduleUrl } from "./module-mock";

const MESSAGES_DIR = path.join(__dirname, "..", "messages");

function readCatalogue(file: string): { notFound?: Record<string, string> } {
  return JSON.parse(readFileSync(path.join(MESSAGES_DIR, file), "utf8"));
}

const en = readCatalogue("en.json").notFound!;
const de = readCatalogue("de.json").notFound!;
const ja = readCatalogue("ja.json").notFound!;

import { MemoryRouter } from "react-router";
import { Fragment, type ReactNode } from "react";
import { meta } from "../app/lib/meta";
import { loaderArgs } from "./loader-args";

// Leave the real locale provider, error copy, anchors and head in place.
moduleMock.module(moduleUrl("../app/providers.tsx"), {
  namedExports: {
    Providers: ({ children }: { children: ReactNode }) => children,
  },
});
moduleMock.module(moduleUrl("../components/layout/LayoutWrapper.tsx"), {
  defaultExport: ({ children }: { children: ReactNode }) =>
    createElement("main", null, children),
});
moduleMock.module(moduleUrl("../src/content/blog.ts"), {
  namedExports: { getBlogPosts: assert.fail, getBlogPost: assert.fail },
});

async function boundary(pathname: string, fallback = "en") {
  const { loader } = await import("../app/routes/system/not-found");
  const { LocaleLayout, Missing } = await import("../app/lib/layout");
  const result = await loader(loaderArgs({ "*": pathname.slice(1) }));
  assert.equal(result.init?.status, 404);
  assert.equal(result.data.unmatched, true);
  const props = pathname
    ? result.data
    : await (
        await import("../app/routes/locale")
      ).loader(loaderArgs({ locale: fallback }));
  const { locale, messages } = props;
  const title = (messages.notFound as { title: string }).title;
  const html = renderToStaticMarkup(
    createElement(
      MemoryRouter,
      { initialEntries: [pathname || "/"] },
      createElement(LocaleLayout, {
        ...props,
        children: createElement(Missing),
      }),
    ),
  );
  const head = (mode: "missing" | "unmatched" | "invalid") =>
    renderToStaticMarkup(
      createElement(
        Fragment,
        null,
        ...meta(
          locale,
          { title: "Home", description: "Description" },
          { title },
          mode,
        ),
      ),
    );
  return { html, head };
}

for (const [pathname, locale, copy] of [
  ["/en/zzz", "en", en],
  ["/de/zzz", "de", de],
  ["/ja/blog/missing-post", "ja", ja],
  ["/x.png", "en", en],
  ["/unknown/zzz", "en", en],
  ["", "de", de],
  ["", "en", en],
] as const) {
  test(`404 for ${pathname || "no path"} renders the ${locale} layout, title and recovery links`, async () => {
    const { head, html } = await boundary(pathname, locale);
    assert.ok(html.includes('data-locale="' + locale + '"'));
    assert.match(html, /<main>/);
    assert.match(html, new RegExp(`<h1[^>]*>${copy.heading}</h1>`));
    assert.match(
      html,
      new RegExp(`<a [^>]*href="/${locale}"[^>]*>${copy.home}</a>`),
    );
    assert.match(
      html,
      new RegExp(
        `<a [^>]*href="/${locale}/download"[^>]*>${copy.download}</a>`,
      ),
    );
    for (const mode of ["missing", "unmatched", "invalid"] as const) {
      const tags = head(mode);
      assert.equal(tags.match(/name="robots"/g)?.length, 1);
      assert.match(tags, /name="robots" content="noindex"/);
      assert.doesNotMatch(tags, /index, follow|name="googlebot"/);
      if (mode !== "invalid")
        assert.ok(
          tags.includes("<title>" + copy.title + " - HyperWhisper</title>"),
        );
    }
  });
}

function is404(value: unknown) {
  return (value as { init?: { status: number } })?.init?.status === 404;
}
test("an invalid locale cannot produce a page, canonical or translated layout", async () => {
  const { loader } = await import("../app/routes/locale");
  const { localizedPageMetadata } = await import(
    "../lib/localized-page-metadata"
  );
  for (const locale of ["x.png", ".env", "unknown"]) {
    await assert.rejects(loader(loaderArgs({ locale })), is404);
    await assert.rejects(
      localizedPageMetadata({ path: "" })({
        params: Promise.resolve({ locale }),
      }),
      is404,
    );
  }
});
test("English-only pages reject a translated route before any content or metadata lookup", async () => {
  for (const page of ["blog", "post"]) {
    const { loader } = await import("../app/routes/marketing/" + page);
    await assert.rejects(
      loader(loaderArgs({ locale: "ja", slug: "missing" })),
      is404,
    );
  }
  for (const page of ["latency", "choosing-a-model"]) {
    const source = readFileSync(
      path.join(__dirname, "..", "app", "[locale]", page, "page.tsx"),
      "utf8",
    );
    const start = source.indexOf("export async function generateMetadata");
    assert.ok(start >= 0);
    assert.match(
      source.slice(start, source.indexOf("\n}\n", start)),
      /if \(locale !== "en"\)[\s{]*notFound\(\)/,
    );
  }
});

test("every locale catalogue has the notFound strings", () => {
  const keys = Object.keys(en).sort();
  const files = readdirSync(MESSAGES_DIR).filter((f) => f.endsWith(".json"));

  assert.equal(files.length, 40);
  for (const file of files) {
    const { notFound } = readCatalogue(file);

    assert.ok(notFound, `${file} has no notFound`);
    assert.deepEqual(Object.keys(notFound).sort(), keys, file);
    for (const key of keys) {
      assert.ok(notFound[key]?.trim(), `${file} notFound.${key}`);
    }
  }
});
