/**
 * #3294: on a phone the floating chat button covered the third top-up choice
 * on /user/dashboard, and "Individuell" was wider than its tile.
 *
 * The button comes from a third-party script and nothing here lays a page out,
 * so this reads the three pieces the fix is made of. That nothing is covered
 * and every label fits was measured in a browser from 320 to 1024 px (de, ar, el, pl).
 */
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { createElement, type ComponentType } from "react";
import { renderToStaticMarkup } from "react-dom/server";

const read = (path: string) =>
  readFileSync(new URL(`../${path}`, import.meta.url), "utf8");

const VIEW_PATH = "../components/customer/dashboard/CloudCreditsCardView.tsx";
const SKELETON_PATH =
  "../components/customer/dashboard/DashboardCardsSkeleton.tsx";

async function render(path: string, props = {}): Promise<string> {
  const { default: Component } = (await import(path)) as {
    default: ComponentType<object>;
  };

  return renderToStaticMarkup(createElement(Component, props));
}

test("on a phone the chat button waits at the end of the dashboard", () => {
  assert.match(
    read("app/[locale]/user/(authenticated)/dashboard/UserDashboardClient.tsx"),
    /return \(\s*<div className="chat-at-page-end /,
  );

  const css = read("styles/globals.css");
  const phone = /@media \(width < 64rem\) \{\n([\s\S]*?)\n\}/.exec(css)?.[1] ?? "";

  // Room for the 60px button that sits 20px above the page's bottom edge.
  assert.match(phone, /\.chat-at-page-end \{\s*padding-bottom: 4rem;/);
  assert.match(phone, /body:has\(\.chat-at-page-end\) \{\s*position: relative;/);
  // An open chat keeps its close button on screen, as everywhere else.
  assert.match(
    phone,
    /body:has\(\.chat-at-page-end\) \.ai-support-bubble:not\(\.is-open\) \{\s*position: absolute;/,
  );
});

test("on a phone the Custom choice has a row of its own", async () => {
  const card = await render(VIEW_PATH, {
    totalCredits: 1,
    locale: "de",
    activeLicenseKey: "HW-TEST",
    tiers: [5, 10].map((amount) => ({
      amount,
      creditsLabel: "Credits",
      minutesLabel: null,
    })),
    labels: { custom: "Individuell", customSub: "dein Betrag" },
    loadingTier: null,
  });

  assert.match(card, /<div class="grid grid-cols-2 gap-2\.5 md:grid-cols-3">/);
  assert.match(
    card,
    /<button[^>]* class="[^"]* col-span-2 md:col-span-1 [^"]*"[^>]*><span[^>]*>Individuell</,
  );
  // The placeholder has the same shape, so nothing moves when the card lands.
  assert.match(
    await render(SKELETON_PATH),
    /grid grid-cols-2 gap-2\.5 md:grid-cols-3.*col-span-2 [^"]*md:col-span-1/,
  );
});
