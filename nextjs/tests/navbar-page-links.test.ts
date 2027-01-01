/**
 * #3301: the navbar's page links loaded a new document, so Back lost the place
 * on the page they left. A router link writes the router's basename into its
 * href and a native <a> does not, which tells the two apart in static markup.
 */
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

import { createElement, type ComponentType } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { MemoryRouter } from "react-router";
import { IntlProvider } from "use-intl";

import { DownloadModalProvider } from "@/contexts/DownloadModalContext";

// A variable specifier: a literal `.tsx` specifier is a TS5097 error here.
const NAVBAR_PATH = "../components/navbar.tsx";

test("page links open inside the app; section links stay native", async () => {
  const { Navbar } = (await import(NAVBAR_PATH)) as { Navbar: ComponentType };
  const messages = JSON.parse(
    readFileSync(new URL("../messages/en.json", import.meta.url), "utf8"),
  ) as Record<string, unknown>;
  const html = renderToStaticMarkup(
    createElement(
      MemoryRouter,
      { basename: "/app", initialEntries: ["/app/en"] },
      createElement(IntlProvider, {
        locale: "en",
        messages,
        timeZone: "UTC",
        children: createElement(DownloadModalProvider, {
          children: createElement(Navbar),
        }),
      }),
    ),
  );
  const hrefs = Array.from(html.matchAll(/<a\b[^>]*\bhref="([^"]*)"/g)).map(
    (m) => m[1],
  );

  for (const page of ["/en/linux", "/en/latency", "/en/choosing-a-model"]) {
    assert.ok(hrefs.includes("/app" + page), `${page} is not a router link`);
    assert.ok(!hrefs.includes(page), `${page} is still a native link`);
  }
  assert.ok(hrefs.includes("/en#features") || hrefs.includes("/#features"));
});
