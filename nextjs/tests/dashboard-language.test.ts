/**
 * #3295: the customer dashboard kept several labels in English in the other 39
 * languages ("Account Keys", "Credit Purchases", "Need help?" and more).
 *
 * Renders the REAL dashboard and header under every locale with that locale's
 * real messages, the screen API and React Query answering with made-up data, and reads the page as a
 * visitor would: every string of the namespace is the locale's own, and none of
 * the English ones is left.
 */
import assert from "node:assert/strict";
import { createRequire } from "node:module";
import { readdirSync, readFileSync } from "node:fs";
import test from "node:test";
import { pathToFileURL } from "node:url";

import { createTranslator } from "use-intl";
import { createElement, Fragment, type ComponentType, type ReactNode } from "react";
import { renderToStaticMarkup } from "react-dom/server";

import { ApiError } from "../src/lib/api/errors";
import { moduleMock, moduleUrl } from "./module-mock";

const MESSAGES = new URL("../messages/", import.meta.url);
const LOCALES = readdirSync(MESSAGES)
  .filter((file) => file.endsWith(".json"))
  .map((file) => file.replace(/\.json$/, ""));

function messagesOf(locale: string) {
  return JSON.parse(readFileSync(new URL(`${locale}.json`, MESSAGES), "utf8"));
}

let currentLocale = "en";
let currentMessages = messagesOf("en");

moduleMock.module("use-intl", {
  namedExports: {
    useLocale: () => currentLocale,
    useTranslations: (namespace: string) =>
      createTranslator({ locale: currentLocale, messages: currentMessages, namespace }),
  },
});
moduleMock.module("react-router", {
  namedExports: {
    Link: ({ to, children, className, hrefLang }: { to: string; children?: ReactNode; className?: string; hrefLang?: string }) =>
      createElement("a", { href: to, className, hrefLang }, children),
    redirect: (to: string) => new Response(null, { status: 307, headers: { location: to } }),
    useLocation: () => ({ pathname: `/${currentLocale}/user/dashboard` }),
    useNavigate: () => () => undefined,
  },
});

const EN: Record<string, string> = messagesOf("en").accountDashboard;
const LICENSE_EN: Record<string, string> = messagesOf("en").licenseKeysCard;

const grant = (id: number, expired: boolean) => ({
  id: `g${id}`,
  createdAt: "2026-10-05T12:00:00Z",
  expiresAt: "2027-10-05T12:00:00Z",
  originalAmount: 5000,
  remainingAmount: 1234,
  refundedAmount: 0,
  status: "active",
  expired,
});
const LICENSES = [
  { id: "l1", key: "HW-AAAA…", status: "granted" },
  { id: "l2", key: "HW-CCCC…", status: "revoked" },
];

/** Flipped per render: an account with keys, or one with none. */
let licenses = LICENSES;

/** Flipped per test: how many purchases there are. The first has expired. */
let purchases = 6;
let loadError: Error | null = null;
let portalError: Error | null = null;

const customer = {
  licensesWithCredits: () => ({ queryKey: ["customer", "licensesWithCredits"] }),
  creditHistory: () => ({ queryKey: ["customer", "creditHistory"] }),
  billingProviders: () => ({ queryKey: ["customer", "billingProviders"] }),
  rotateAccountKey: async () => ({ id: "l1", key: "HW-NEW", cloudCleared: true }),
  deleteAccountKey: async () => ({ id: "l1", cloudCleared: true }),
  issueAccountKey: async () => ({ id: "l3", key: "HW-NEW" }),
  stripePortalUrl: async () => ({ url: "https://example.test/portal" }),
};

moduleMock.module(moduleUrl("../src/lib/api/customer.ts"), {
  namedExports: customer,
});
moduleMock.module(
  pathToFileURL(createRequire(import.meta.url).resolve("@tanstack/react-query")).href,
  {
  namedExports: {
    useQuery: (options: { queryKey?: unknown[] }) => {
      const name = options.queryKey?.[1];
      const data =
        name === "licensesWithCredits"
          ? { licenses, totalCredits: 5000, totalMinutesRemaining: 2994, creditsPerMinute: 1.67 }
          : name === "creditHistory"
            ? { grants: Array.from({ length: purchases }, (_, i) => grant(i, i === 0)) }
            : { hasStripe: true, hasPolar: true };

      return {
        data,
        isLoading: false,
        isFetching: false,
        error: name === "licensesWithCredits" ? loadError : null,
      };
    },
    useMutation: () => ({ mutate: () => undefined, isPending: false, error: portalError }),
    useQueryClient: () => ({
      invalidateQueries: () => undefined,
      setQueryData: () => undefined,
    }),
  },
  },
);
moduleMock.module(moduleUrl("../src/lib/auth-client.ts"), {
  namedExports: { authClient: { signOut: async () => ({ error: null }) } },
});
const DASHBOARD = "../app/routes/portal/authenticated/dashboard/UserDashboardClient.tsx";
const HEADER = "../components/user/UserHeader.tsx";

async function load(path: string): Promise<ComponentType<object>> {
  return ((await import(path)) as { default: ComponentType<object> }).default;
}

/** The text and the tooltips of the dashboard page, one string per line. */
async function pageText(locale: string, keys = LICENSES): Promise<string[]> {
  currentLocale = locale;
  currentMessages = messagesOf(locale);
  licenses = keys;
  const user = { id: "u1", email: "someone@example.com" };
  const html = renderToStaticMarkup(
    createElement(
      Fragment,
      null,
      createElement(await load(HEADER), { user, locale, isAdmin: false } as object),
      createElement(await load(DASHBOARD), { user, canRotateKeys: true } as object),
    ),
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
    LICENSE_EN.hiddenNote,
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
  assert.ok(page.includes("HW-AAAA…"), "the saved key is masked");
  assert.ok(!page.includes("HW-AAAA-BBBB"), "the full saved key is absent");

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
    const messages = messagesOf(locale);
    const own: Record<string, string> = messages.accountDashboard;

    assert.match(messages.licenseKeysCard.linkLimited, /15/);
    assert.notEqual(messages.licenseKeysCard.linkLimited, LICENSE_EN.linkLimited);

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
    assert.ok(page.includes(messagesOf(locale).licenseKeysCard.hiddenNote));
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

test("account load and billing errors are translated and keep the email requirement", async (t) => {
  t.after(() => {
    loadError = portalError = null;
  });
  const de = messagesOf("de");
  loadError = new Error("Could not load account");
  portalError = new Error("Could not open portal");
  const page = await pageText("de");
  assert.ok(page.includes(de.accountDashboard.loadFailed));
  assert.ok(page.includes(de.accountDashboard.portalFailed));
  assert.ok(!page.includes(loadError.message) && !page.includes(portalError.message));

  portalError = new ApiError({ code: "NOT_FOUND", message: "No Stripe billing history found" });
  assert.ok((await pageText("de")).includes(de.accountDashboard.noStripeHistory));
  portalError = new ApiError({ code: "FORBIDDEN", message: "Sign in by email" });
  assert.ok((await pageText("de")).includes(de.licenseKeysCard.billingNeedsEmail));
});
