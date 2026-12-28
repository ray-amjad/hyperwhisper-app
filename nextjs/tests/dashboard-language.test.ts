/**
 * #3295: the customer dashboard kept several labels in English in the other 39
 * languages ("Account Keys", "Credit Purchases", "Need help?" and more).
 *
 * Renders the REAL dashboard and header under every locale with that locale's
 * real messages, tRPC answering with made-up data, and reads the page as a
 * visitor would: every string of the namespace is the locale's own, and none of
 * the English ones is left.
 */
import assert from "node:assert/strict";
import { readdirSync, readFileSync } from "node:fs";
import test from "node:test";

import { NextIntlClientProvider } from "next-intl";
import { createElement, Fragment, type ComponentType } from "react";
import { renderToStaticMarkup } from "react-dom/server";

import { moduleMock, moduleUrl } from "./module-mock";

const MESSAGES = new URL("../messages/", import.meta.url);
const LOCALES = readdirSync(MESSAGES)
  .filter((file) => file.endsWith(".json"))
  .map((file) => file.replace(/\.json$/, ""));

function messagesOf(locale: string) {
  return JSON.parse(readFileSync(new URL(`${locale}.json`, MESSAGES), "utf8"));
}

const EN: Record<string, string> = messagesOf("en").accountDashboard;

const grant = (id: number, expired: boolean) => ({
  id: `g${id}`,
  createdAt: "2026-10-05T12:00:00Z",
  expiresAt: "2027-10-05T12:00:00Z",
  originalAmount: 5000,
  remainingAmount: 1234,
  expired,
});
const LICENSES = [
  { id: "l1", key: "HW-AAAA-BBBB", status: "granted" },
  { id: "l2", key: "HW-CCCC-DDDD", status: "revoked" },
];

/** Flipped per render: an account with keys, or one with none. */
let licenses = LICENSES;

/** Flipped per test: how many purchases there are. The first has expired. */
let purchases = 6;

const mutation = () => ({
  mutate: () => undefined,
  isPending: false,
  error: null,
});

moduleMock.module(moduleUrl("../lib/trpc/client.ts"), {
  namedExports: {
    api: {
      useUtils: () => ({ customer: { licensesWithCredits: {} } }),
      customer: {
        licensesWithCredits: {
          useQuery: () => ({
            data: {
              licenses,
              totalCredits: 5000,
              totalMinutesRemaining: 2994,
              creditsPerMinute: 1.67,
            },
            isLoading: false,
            error: null,
          }),
        },
        creditHistory: {
          useQuery: () => ({
            data: {
              grants: Array.from({ length: purchases }, (_, i) => grant(i, i === 0)),
            },
            isLoading: false,
            error: null,
          }),
        },
        billingProviders: {
          useQuery: () => ({ data: { hasStripe: true, hasPolar: true } }),
        },
        stripePortalUrl: { useMutation: mutation },
        rotateAccountKey: { useMutation: mutation },
        deleteAccountKey: { useMutation: mutation },
        issueAccountKey: { useMutation: mutation },
      },
    },
  },
});
moduleMock.module(moduleUrl("../src/lib/auth-client.ts"), {
  namedExports: { authClient: { signOut: async () => ({ error: null }) } },
});
moduleMock.module(moduleUrl("../src/i18n/navigation.ts"), {
  namedExports: { Link: "a" },
});

const DASHBOARD =
  "../app/[locale]/user/(authenticated)/dashboard/UserDashboardClient.tsx";
const HEADER = "../components/user/UserHeader.tsx";

async function load(path: string): Promise<ComponentType<object>> {
  return ((await import(path)) as { default: ComponentType<object> }).default;
}

/** The text and the tooltips of the dashboard page, one string per line. */
async function pageText(locale: string, keys = LICENSES): Promise<string[]> {
  licenses = keys;
  const user = { id: "u1", email: "someone@example.com" };
  const html = renderToStaticMarkup(
    createElement(NextIntlClientProvider, {
      locale,
      messages: messagesOf(locale),
      timeZone: "UTC",
      children: createElement(
        Fragment,
        null,
        createElement(await load(HEADER), { user, locale, isAdmin: false } as object),
        createElement(await load(DASHBOARD), {
          user,
          isAdmin: false,
          canRotateKeys: true,
        } as object),
      ),
    }),
  );
  const titles = Array.from(html.matchAll(/ title="([^"]*)"/g), (m) => m[1]);

  return [...html.replace(/<[^>]+>/g, "\n").split("\n"), ...titles]
    .map((line) =>
      line.replace(/&#x27;/g, "'").replace(/&amp;/g, "&").trim(),
    )
    .filter(Boolean);
}

/** The strings a signed-in customer reads with no click, as English renders them. */
const VISIBLE = [
  "title",
  "needHelp",
  "accountKeys",
  "showKey",
  "copyKey",
  "active",
  "inactive",
  "purchases",
  "billing",
  "signOut",
] as const;

test("the English dashboard still reads as before", async () => {
  const page = await pageText("en");

  for (const line of [
    "Dashboard",
    "Account Keys",
    "Show Account Key",
    "Copy to clipboard",
    "Active",
    "Inactive",
    "Credit Purchases",
    "5,000 credits",
    "expires Oct 5, 2027",
    "1,234 left",
    "Show all 6",
    "Billing & Invoices",
    "Stripe Portal",
    "Polar Portal",
    "Need help?",
    "Sign Out",
  ]) {
    assert.ok(page.includes(line), `"${line}" is missing`);
  }

  // Two purchases fit without folding, so the expired one is on screen.
  purchases = 2;
  assert.ok((await pageText("en")).includes("expired Oct 5, 2027"));
  purchases = 6;

  const empty = await pageText("en", []);

  assert.ok(empty.includes("No Account Keys found"));
  assert.ok(empty.includes("Get an Account Key"));
});

/**
 * Translations spelled as in English: "credits" is the same loanword in Dutch
 * and Greek, and a French key ("une clé") is "Active" or "Inactive".
 */
const SAME_WORD = new Set(["credits", "fr.active", "fr.inactive"]);

for (const locale of LOCALES.filter((code) => code !== "en")) {
  test(`${locale}: the dashboard's labels are in the page's language`, async () => {
    const own: Record<string, string> = messagesOf(locale).accountDashboard;

    assert.deepEqual(Object.keys(own), Object.keys(EN));
    for (const [key, english] of Object.entries(EN)) {
      const placeholders = (text: string) =>
        Array.from(text.matchAll(/\{(\w+)[,}]/g), (m) => m[1]).sort();

      assert.deepEqual(placeholders(own[key]), placeholders(english), key);
      if (!SAME_WORD.has(key) && !SAME_WORD.has(`${locale}.${key}`)) {
        assert.notEqual(own[key], english, key);
      }
    }

    const page = await pageText(locale);

    for (const key of VISIBLE) assert.ok(page.includes(own[key]), key);
    for (const provider of ["Stripe", "Polar"]) {
      assert.ok(page.includes(own.portal.replace("{provider}", provider)));
    }
    const english = [...(await pageText("en")), "No Account Keys found"];
    // The same in every language: addresses, amounts and keys.
    const neutral =
      /@|^[$\d~]|^HW-|^HyperWhisper$|^Cloud Credits$|^\S*•|^→$|^·$|^Custom$/;
    const left = [...page, ...(await pageText(locale, []))].filter(
      (line) =>
        english.includes(line) &&
        !neutral.test(line) &&
        !(locale === "fr" && [own.active, own.inactive].includes(line)),
    );

    assert.deepEqual(left, []);
  });
}
