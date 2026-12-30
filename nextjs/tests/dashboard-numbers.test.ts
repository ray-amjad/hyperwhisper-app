/**
 * #1662: the portal's minutes had no thousands separator, and one credit read
 * "1 credits".
 *
 * Renders the real dashboard cards with the real messages of several locales. The
 * admin Customers page needs its whole query to render, so its source is read
 * for the one minutes helper instead.
 */
import assert from "node:assert/strict";
import { createRequire } from "node:module";
import { readFileSync } from "node:fs";
import test from "node:test";
import { pathToFileURL } from "node:url";

import { IntlProvider } from "use-intl";
import { createElement, type ComponentType } from "react";
import { renderToStaticMarkup } from "react-dom/server";

import {
  createCreditHistoryPresenter,
  type PaidCreditGrant,
} from "../src/lib/portal/customer-credit-history";
import { moduleMock, moduleUrl } from "./module-mock";

let grants: PaidCreditGrant[] = [];

function pack(
  originalAmount: number,
  refundedAmount = 0,
  remainingAmount = originalAmount - refundedAmount,
): PaidCreditGrant {
  return {
    id: String(originalAmount),
    createdAt: new Date("2026-10-01T00:00:00Z"),
    expiresAt: null,
    originalAmount,
    remainingAmount,
    refundedAmount,
    status: remainingAmount === 0 && refundedAmount > 0 ? "refunded" : "active",
  };
}

moduleMock.module(moduleUrl("../src/lib/api/customer.ts"), {
  namedExports: {
    creditHistory: () => ({ queryKey: ["customer", "creditHistory"] }),
  },
});
moduleMock.module(
  pathToFileURL(createRequire(import.meta.url).resolve("@tanstack/react-query")).href,
  {
    namedExports: {
      useQuery: () => ({
        data: createCreditHistoryPresenter()(grants),
        isLoading: false,
        error: null,
      }),
    },
  },
);

const CARDS = "../components/customer/dashboard";

async function text(card: string, locale: string, props = {}): Promise<string> {
  const { default: Card } = (await import(`${CARDS}/${card}.tsx`)) as {
    default: ComponentType<object>;
  };
  const html = renderToStaticMarkup(
    createElement(IntlProvider, {
      locale,
      messages: JSON.parse(
        readFileSync(new URL(`../messages/${locale}.json`, import.meta.url), "utf8"),
      ),
      timeZone: "UTC",
      children: createElement(Card, props),
    }),
  );

  return html.replace(/<[^>]+>/g, "|");
}

const RICH = {
  topUpKeyId: "test-key-id",
  creditsPerMinute: 1.67,
  totalCredits: 1035373,
  totalMinutesRemaining: 619984,
};

test("the balance and every minutes count are grouped", async () => {
  const en = await text("CloudCreditsCard", "en", RICH);

  assert.match(en, /\|1,035,373\|/);
  assert.match(en, /~619,984 minutes remaining/);
  // The $5 and $10 tiles: 5,000 and 10,000 credits at 1.67 a minute.
  assert.match(en, /~2,994 min\|/);
  assert.match(en, /~5,988 min\|/);
});

test("they are grouped the way the page's language does", async () => {
  const de = await text("CloudCreditsCard", "de", RICH);

  assert.match(de, /\|1\.035\.373\|/);
  assert.match(de, /~619\.984 Minuten übrig/);
});

test("one credit is singular", async () => {
  grants = [pack(1), pack(2), pack(5000)];

  assert.match(
    await text("CreditHistoryCard", "en"),
    /\|1 credit\|.*\|2 credits\|.*\|5,000 credits\|/,
  );
  // Russian has three forms for these counts.
  assert.match(
    await text("CreditHistoryCard", "ru"),
    /\|1 кредит\|.*\|2 кредита\|.*\|5\u00a0000 кредитов\|/,
  );
});

test("every minutes count on the admin Customers page is grouped", () => {
  const source = readFileSync(
    new URL(
      "../app/routes/portal/authenticated/customers/CustomersClient.tsx",
      import.meta.url,
    ),
    "utf8",
  );

  // The one division sits in the helper, inside the grouping formatter.
  assert.deepEqual(source.match(/.*\/ CREDITS_PER_MINUTE.*/g), [
    "  return formatCredits(Math.floor(credits / CREDITS_PER_MINUTE));",
  ]);
  assert.equal(source.match(/\{formatMinutes\([^}]*\)\} min/g)?.length, 3);
});

test("minutes remaining use the page's plural rules", async () => {
  const minutes = (locale: string, count: number) =>
    text("CloudCreditsCard", locale, { ...RICH, totalMinutesRemaining: count });

  assert.match(await minutes("en", 1), /~1 minute remaining/);
  assert.match(await minutes("de", 1), /~1 Minute übrig/);
  assert.match(await minutes("ru", 2), /2 минуты/);
  assert.match(await minutes("ru", 5), /5 минут/);
  assert.match(await minutes("pl", 22), /22 minuty/);
  assert.doesNotMatch(await minutes("en", 0), /minutes? remaining/);
});

test("credit history distinguishes refunds from spending, even when a partial refund closes a pack", async () => {
  grants = [pack(5000, 5000)];
  const full = await text("CreditHistoryCard", "en");
  assert.match(full, /5,000 credits/);
  assert.match(full, /Refunded/);
  assert.doesNotMatch(full, /0 left/);

  grants = [{ ...pack(5000, 0, 0), status: "refunded" }];
  assert.match(await text("CreditHistoryCard", "en"), /Refunded/);

  grants = [pack(5000, 1250, 3000)];
  assert.match(await text("CreditHistoryCard", "en"), /1,250 refunded/);
  assert.match(await text("CreditHistoryCard", "de"), /1[.]250 erstattet/);
  assert.match(await text("CreditHistoryCard", "en"), /3,000 left/);

  grants = [pack(5000, 1250, 0)];
  assert.match(await text("CreditHistoryCard", "en"), /1,250 refunded/);

  grants = [pack(5000, 0, 0)];
  const spent = await text("CreditHistoryCard", "en");
  assert.match(spent, /0 left/);
  assert.doesNotMatch(spent, /refund/i);
});
