/**
 * #1963: the order summary on /credits printed its credit count in the
 * runtime's locale: the server's in the HTML, the visitor's in the browser. On
 * a German or French computer the two differ, React found another text than the
 * server sent (hydration error #418) and drew the page again. The count now
 * follows the page's language, which is the same on both sides.
 *
 * Renders the real form with the real messages. This runtime is en-US, so a
 * count in the runtime's locale shows as "5,000" on every page below.
 */
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

import { NextIntlClientProvider } from "next-intl";
import { createElement, type ComponentType } from "react";
import { renderToStaticMarkup } from "react-dom/server";

// A variable specifier: a literal `.tsx` specifier is TS5097 under this tsconfig.
const FORM_PATH = "../components/credits/CreditsPurchase.tsx";

async function summaryCount(locale: string): Promise<string | undefined> {
  const messages = JSON.parse(
    readFileSync(new URL(`../messages/${locale}.json`, import.meta.url), "utf8"),
  );
  const { default: CreditsPurchase } = (await import(FORM_PATH)) as {
    default: ComponentType<{ locale: string }>;
  };
  const html = renderToStaticMarkup(
    createElement(NextIntlClientProvider, {
      locale,
      messages,
      timeZone: "UTC",
      children: createElement(CreditsPurchase, { locale }),
    }),
  );
  const label = `<span>${messages.buyCredits.summaryCredits}</span>`;

  assert.ok(html.includes(label), "the summary row is on the page");

  return /^<span[^>]*>([^<]*)<\/span>/.exec(html.split(label)[1])?.[1];
}

test("the summary's credit count is written in the page's language", async () => {
  assert.equal(new Intl.NumberFormat().format(5000), "5,000");
  assert.equal(await summaryCount("en"), "5,000");
  assert.equal(await summaryCount("de"), "5.000");
  // French groups with a narrow no-break space.
  assert.equal(await summaryCount("fr"), "5\u202f000");
});
