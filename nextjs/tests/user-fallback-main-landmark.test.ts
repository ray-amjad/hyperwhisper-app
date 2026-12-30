/**
 * #2703: under /user, LayoutWrapper leaves out the navbar, the footer and the
 * <main>, because the portal layout and the sign-in page bring their own. The
 * 404 and the error page replace those, so they had no <main> at all. They now
 * bring one there, and only there: on every other route LayoutWrapper's <main>
 * is already around them.
 *
 * The shell was also picked by a substring, so /en/users or a blog slug that
 * starts with "user" lost the navbar, the footer and the <main>.
 */
import assert from "node:assert/strict";
import test from "node:test";

import { createElement, type ComponentType, type ReactNode } from "react";
import { renderToStaticMarkup } from "react-dom/server";

import * as realRouter from "react-router";

import { moduleMock, moduleUrl } from "./module-mock";

let pathname = "/en";

moduleMock.module("react-router", {
  namedExports: { ...realRouter, useLocation: () => ({ pathname }) },
});
moduleMock.module("use-intl", {
  namedExports: { useTranslations: () => (key: string) => key },
});
moduleMock.module(moduleUrl("../components/navbar.tsx"), {
  namedExports: { Navbar: () => createElement("nav") },
});
moduleMock.module(moduleUrl("../components/landing/FooterSection.tsx"), {
  defaultExport: () => createElement("footer"),
});
moduleMock.module(moduleUrl("../components/open-source-banner.tsx"), {
  namedExports: { OpenSourceBanner: () => null },
});

async function render(
  path: string,
  file: string,
  props: Record<string, unknown> = {},
): Promise<string> {
  pathname = path;
  const { default: LayoutWrapper } = (await import(
    `../components/layout/${"LayoutWrapper"}.tsx`
  )) as { default: ComponentType<{ children: ReactNode }> };
  const { default: Page } = (await import(file)) as {
    default: ComponentType<Record<string, unknown>>;
  };

  return renderToStaticMarkup(
    createElement(LayoutWrapper, null, createElement(Page, props)),
  );
}

const PAGES: [string, string, Record<string, unknown>][] = [
  [
    "404",
    "../components/layout/NotFoundContent.tsx",
    {
      copyByLocale: {
        en: { title: "t", heading: "h", description: "d", home: "o", download: "l" },
      },
      fallbackLocale: "en",
    },
  ],
  [
    "error page",
    "../app/routes/marketing/error.tsx",
    { error: new Error("boom"), reset: () => {} },
  ],
];

for (const [name, file, props] of PAGES) {
  test(`the ${name} has exactly one <main>, in and out of the portal`, async () => {
    for (const path of [
      "/en/user/zzz",
      "/de/user/sign-in",
      "/en/user",
      "/en/zzz",
      "/en/users",
      "/en/blog/user-guide",
    ]) {
      const html = await render(path, file, props);

      assert.equal(html.match(/<main\b/g)?.length ?? 0, 1, path);
    }
  });
}

test("only the portal goes without the navbar and the footer", async () => {
  const [, file, props] = PAGES[0];

  for (const [path, bare] of [
    ["/en/user/zzz", true],
    ["/en/user", true],
    ["/en/users", false],
    ["/en/blog/user-guide", false],
    ["/en/zzz", false],
  ] as const) {
    const html = await render(path, file, props);

    assert.equal(!/<nav\b/.test(html), bare, `${path}: navbar`);
    assert.equal(!/<footer\b/.test(html), bare, `${path}: footer`);
  }
});
