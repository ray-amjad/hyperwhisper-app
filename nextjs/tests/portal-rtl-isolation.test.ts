/**
 * #1659: on an RTL locale (/ar/) the portal's English-only fragments must not
 * be reordered by the page's direction. The Account Keys card is rendered for
 * real; the other two components need tRPC data, so their source is checked
 * for the isolating markup instead.
 *
 * WHAT IT DOES NOT PROVE: how a browser lays the row out; a Playwright run on
 * /ar/user/dashboard and /ar/user/devices does that.
 */
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import * as React from "react";
import { renderToStaticMarkup } from "react-dom/server";

import "./next-intl-english";

// A variable specifier: a literal `.tsx` specifier is TS5097 under this tsconfig.
const CARD_PATH = "../components/customer/dashboard/LicenseKeysCard.tsx";

// Built from parts so no credential-shaped literal sits in the source.
const SAMPLE = ["HW", "CUST", "AAAA", "BBBB", "CCCC"].join("-");

const source = (path: string) =>
  readFileSync(new URL(path, import.meta.url), "utf8");

test("a masked Account Key is forced left-to-right", async () => {
  const { default: LicenseKeysCard } = (await import(CARD_PATH)) as {
    default: React.ComponentType<{
      licenses: { id: string; key: string; status: string }[];
    }>;
  };
  const html = renderToStaticMarkup(
    React.createElement(LicenseKeysCard, {
      licenses: [{ id: "l1", key: SAMPLE, status: "granted" }],
    }),
  );
  assert.match(html, /<code dir="ltr"[^>]*>HW-CUST-••••-••••-••••<\/code>/);
});

test("credit amounts and their words sit in one isolate", () => {
  const src = source("../components/customer/dashboard/CreditHistoryCard.tsx");
  assert.match(
    src,
    /<bdi>\{t\("credits", \{ count: grant\.originalAmount \}\)\}<\/bdi>/,
  );
  assert.match(
    src,
    /<bdi>\s*\{t\("creditsLeft", \{\s*count: grant\.expired \? 0 : grant\.remainingAmount,\s*\}\)\}\s*<\/bdi>/,
  );
});

test("a device name is isolated and the id gap sits on the parent", () => {
  const src = source(
    "../app/[locale]/user/(authenticated)/devices/DevicesClient.tsx",
  );
  assert.match(
    src,
    /<div className="flex flex-wrap items-baseline gap-x-2">\s*\{device\.deviceName && \(\s*<bdi className="text-white text-sm [^"]*">\s*\{device\.deviceName\}\s*<\/bdi>\s*\)\}\s*<DeviceId id=\{device\.deviceId\} \/>/,
  );
  // The id itself always reads left to right (#1660).
  assert.match(src, /aria-label=\{`Copy device id \$\{id\}`\}[\s\S]{0,300}dir="ltr"/);
});
