/**
 * #2265: every page built with `localizedPageMetadata` sent the HOME page's
 * og:title and og:description, and the [locale] layout's `twitter` block sent
 * the home title, so a shared /download link unfurled as the home page.
 *
 * Resolve page metadata with the renderer that writes the document head
 * and the same catalogues used by the locale loader.
 */
import assert from "node:assert/strict";
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { createRequire } from "node:module";
import { isValidElement } from "react";
import { meta, type Metadata } from "../app/lib/meta";
import { loaderArgs } from "./loader-args";
import { signInMetadata } from "../app/lib/redirect.server";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { moduleMock, moduleUrl } from "./module-mock";

const ROOT = fileURLToPath(new URL("..", import.meta.url));

type Catalogue = Record<string, Record<string, unknown>>;

const LOCALES = readdirSync(join(ROOT, "messages"))
  .filter((f) => f.endsWith(".json"))
  .map((f) => f.replace(/\.json$/, ""));

const catalogues = new Map<string, Catalogue>(
  LOCALES.map((locale) => [
    locale,
    JSON.parse(
      readFileSync(join(ROOT, `messages/${locale}.json`), "utf8"),
    ) as Catalogue,
  ]),
);

function translate(locale: string, namespace: string, key: string): string {
  const value = catalogues.get(locale)?.[namespace]?.[key];

  assert.equal(typeof value, "string", `${locale} ${namespace}.${key}`);

  return value as string;
}

moduleMock.module("next-intl/server", {
  namedExports: {
    setRequestLocale: () => {},
    getMessages: async () => ({}),
    getTranslations: async ({
      locale,
      namespace,
    }: {
      locale: string;
      namespace: string;
    }) => {
      return (key: string) => translate(locale, namespace, key);
    },
  },
});

// Vite handles these imports in a build. The loader reads no font files.
moduleMock.module(moduleUrl("../app/styles/fonts/mono.css"), {
  defaultExport: {},
});
createRequire(import.meta.url).extensions[".woff2?url="] = (module) => {
  module.exports = "";
};
moduleMock.module(moduleUrl("../components/credits/CreditsPurchase.tsx"), {
  defaultExport: () => null,
});

type MetadataModule = {
  generateMetadata: (props: {
    params: Promise<{ locale: string }>;
  }) => Promise<Metadata>;
};

async function load(file: string): Promise<MetadataModule> {
  // A VARIABLE specifier: a literal `.tsx` specifier is a TS5097 error here.
  if (file === "page.tsx") {
    const home = await import("../app/routes/marketing/home");
    return {
      generateMetadata: async ({ params }) =>
        (await home.loader(loaderArgs(await params))).metadata,
    };
  }
  if (file === "user/sign-in/layout.tsx")
    return { generateMetadata: signInMetadata };
  const modulePath = `../app/[locale]/${file}`;

  return (await import(modulePath)) as MetadataModule;
}

const PAGES = [
  { file: "page.tsx", path: "", en: undefined },
  {
    file: "credits/page.tsx",
    path: "/credits",
    en: "Cloud Credits - HyperWhisper",
  },
  {
    file: "download/layout.tsx",
    path: "/download",
    en: "Download - HyperWhisper",
  },
  {
    file: "older-versions/layout.tsx",
    path: "/older-versions",
    en: "Older Versions - HyperWhisper",
  },
  {
    file: "open-source/page.tsx",
    path: "/open-source",
    en: "Open Source | HyperWhisper",
  },
  {
    file: "linux/page.tsx",
    path: "/linux",
    en: "Wispr Flow for Linux? Try HyperWhisper Voice Dictation",
  },
  {
    file: "purchase-success/layout.tsx",
    path: "/purchase-success",
    en: "Purchase Successful - HyperWhisper",
  },
  {
    file: "support/layout.tsx",
    path: "/support",
    en: "Support - HyperWhisper",
  },
  {
    file: "user/sign-in/layout.tsx",
    path: "/user/sign-in",
    en: "Sign In - HyperWhisper",
  },
  {
    file: "legal/privacy-policy/page.tsx",
    path: "/legal/privacy-policy",
    en: "Privacy Policy - HyperWhisper",
  },
  {
    file: "legal/terms-of-service/page.tsx",
    path: "/legal/terms-of-service",
    en: "Terms of Service - HyperWhisper",
  },
  {
    file: "legal/refund-policy/page.tsx",
    path: "/legal/refund-policy",
    en: "Refund Policy - HyperWhisper",
  },
];

for (const { file, path, en } of PAGES) {
  const route = path === "" ? "/ (home)" : path;

  test(`${route}: og and twitter title and description are the page's own, in all ${LOCALES.length} locales`, async () => {
    const page = await load(file);

    assert.equal(LOCALES.length, 40);
    for (const locale of LOCALES) {
      const params = Promise.resolve({ locale });
      const leaf = await page.generateMetadata({ params });
      const defaults = {
        title: translate(locale, "metadata", "title"),
        description: translate(locale, "metadata", "description"),
      };
      const tags = meta(locale, defaults, leaf);
      const fields = new Map<string, string[]>();
      for (const tag of tags) {
        if (
          !isValidElement<{
            name?: string;
            property?: string;
            content?: string;
            children?: string;
          }>(tag)
        )
          continue;
        const key =
          tag.type === "title"
            ? "title"
            : (tag.props.property ?? tag.props.name);
        if (!key) continue;
        fields.set(key, [
          ...(fields.get(key) ?? []),
          tag.props.content ?? tag.props.children ?? "",
        ]);
      }
      function one(key: string) {
        const matches = fields.get(key);
        assert.equal(matches?.length, 1, `${locale} ${route} ${key}`);
        return matches![0];
      }
      const where = `${locale} ${route}`;
      const title = one("title");
      const homeTitle = translate(locale, "metadata", "title");
      const homeDescription = translate(locale, "metadata", "description");

      assert.ok(title, `${where} has no <title>`);
      if (locale === "en" && en) assert.equal(title, en, where);
      if (path === "") assert.equal(title, homeTitle, where);
      else assert.notEqual(title, homeTitle, where);

      // The bug: these were the home page's strings on every page.
      assert.equal(one("og:title"), title, `${where} og:title`);
      assert.equal(one("twitter:title"), title, `${where} twitter:title`);
      assert.equal(
        one("og:description"),
        one("description") ?? undefined,
        `${where} og:description`,
      );
      assert.equal(
        one("twitter:description"),
        one("description") ?? undefined,
        `${where} twitter:description`,
      );
      // Sign-in has no description of its own, so it keeps the layout's.
      if (path !== "" && path !== "/user/sign-in") {
        assert.notEqual(one("description"), homeDescription, where);
      }

      // Unchanged: the og image list, site name, type, locale and url.
      assert.equal(one("og:type"), "website", where);
      assert.equal(one("og:site_name"), "HyperWhisper", where);
      assert.match(one("og:locale"), /^[a-z]{2,3}_[A-Z]{2}$/, where);
      assert.equal(
        String(one("og:url")),
        `https://www.hyperwhisper.com/${locale}${path}`,
        where,
      );
      assert.deepEqual(
        fields.get("og:image"),
        ["https://www.hyperwhisper.com/og-image.png"],
        where,
      );
      assert.equal(one("twitter:card"), "summary_large_image", where);
      assert.equal(one("twitter:creator"), "@theramjad", where);
      assert.deepEqual(
        fields.get("twitter:image"),
        ["https://www.hyperwhisper.com/og-image.png"],
        where,
      );
    }
  });
}
