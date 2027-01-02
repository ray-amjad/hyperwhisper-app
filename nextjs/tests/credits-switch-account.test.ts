/**
 * #2936: an app's `/credits?license_key=…` link opened in a browser that is
 * signed in to ANOTHER account. It went straight to that account's dashboard,
 * and the wrong account was topped up. The page now asks which one.
 *
 * The real page, lookup and database layer (`credit-ledger-harness.ts`,
 * Postgres or D1); the session, the request headers and the limiter's binding
 * are stand-ins. Every locale is rendered with its own messages.
 */
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { after, before, beforeEach, describe, test } from "node:test";

import { eq } from "drizzle-orm";
import { IntlProvider } from "use-intl";
import { createMemoryRouter, RouterProvider } from "react-router";
import { loaderArgs } from "./loader-args";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";

import {
  db,
  loadDbLayer,
  resetDatabase,
  seedUser,
} from "./credit-ledger-harness";
import { consoleSilencer, moduleMock, moduleUrl } from "./module-mock";
import * as schema from "../src/db/schema";
import { localeCodes } from "../src/i18n/locale-codes.mjs";

const THEIR_KEY = "HW-THEI-RKEY-2222-3333";
const MY_KEY = "HW-MYMY-MYMY-2222-3333";
const UNKNOWN_KEY = "HW-NONE-NONE-2222-3333";
const SIGN_IN = "/en/user/sign-in?returnTo=/en/user/dashboard";

type Messages = Record<string, Record<string, string>>;
const messagesOf = (locale: string) =>
  JSON.parse(
    readFileSync(new URL(`../messages/${locale}.json`, import.meta.url), "utf8"),
  ) as Messages;
const EN = messagesOf("en").switchAccount;

let visitor: { id: string; email: string } | null = null;
let clientIP = "203.0.113.1";
const counted = new Map<string, number>();

moduleMock.module(moduleUrl("../src/lib/auth.ts"), {
  namedExports: {
    getPortalSession: async () => (visitor ? { user: visitor } : null),
  },
});
moduleMock.module(moduleUrl("../src/lib/auth-client.ts"), {
  namedExports: { authClient: { signOut: async () => ({ error: null }) } },
});
moduleMock.module(moduleUrl("../lib/rate-limit.ts"), {
  namedExports: {
    accountLinkRateLimiter: {
      limit: async (id: string) => {
        counted.set(id, (counted.get(id) ?? 0) + 1);

        return { success: counted.get(id)! <= 10 };
      },
    },
  },
});
const logLines: string[] = [];
const logging = consoleSilencer(["log", "warn", "error"], logLines);
let L: Awaited<ReturnType<typeof loadDbLayer>>;

before(async () => {
  L = await loadDbLayer();
});

beforeEach(async () => {
  await resetDatabase();
  await seedUser("me");
  await seedUser("them");
  await setEmail("me", "me@example.test");
  await setEmail("them", "jane@example.test");
  await L.insertAccountKey({ key: MY_KEY, email: "me@example.test", userId: "me" });
  await L.insertAccountKey({
    key: THEIR_KEY,
    email: "jane@example.test",
    userId: "them",
  });
  visitor = { id: "me", email: "me@example.test" };
  clientIP = "203.0.113.1";
  counted.clear();
  logLines.length = 0;
  logging.silence();
});

after(() => logging.restore());

const setEmail = (id: string, email: string) =>
  db.update(schema.user).set({ email }).where(eq(schema.user.id, id));

/** Opens a link as a browser does, through the page's redirect to itself. */
async function open(searchParams: Record<string, string>, locale = "en") {
  const first = await visit(searchParams, locale);
  const next = first.redirectedTo && new URL(first.redirectedTo, "http://x");

  // No page is rendered at the link's own URL, so its HTML cannot repeat it.
  if (Object.values(searchParams).some((v) => /^\s*HW-/i.test(v))) {
    assert.ok(next, "a URL with a key is never a page");
    assert.doesNotMatch(next.href, /HW-/i);
  }
  if (!next || next.pathname !== `/${locale}/credits`) return first;

  return visit(Object.fromEntries(next.searchParams), locale);
}

/** One request: where it redirects, or its HTML. */
async function visit(searchParams: Record<string, string>, locale: string) {
  const { default: CreditsPage, loader } = await import("../app/routes/marketing/credits");
  const args = loaderArgs({ locale });
  args.url.search = new URLSearchParams(searchParams).toString();
  args.request.headers.set("cf-connecting-ip", clientIP);
  let page;
  try {
    page = await loader(args);
  } catch (error) {
    if (!(error instanceof Response)) throw error;
    assert.equal(error.status, 307);
    return { redirectedTo: error.headers.get("location"), html: "" };
  }
  assert.ok(!JSON.stringify(page).includes(THEIR_KEY.slice(8)));
  const router = createMemoryRouter(
    [{ id: "credits", path: "/", Component: CreditsPage }],
    { hydrationData: { loaderData: { credits: page } } },
  );
  const html = renderToStaticMarkup(
    createElement(
      IntlProvider,
      { locale, messages: messagesOf(locale), timeZone: "UTC" } as never,
      createElement(RouterProvider, { router }),
    ),
  ).replaceAll("&#x27;", "'");
  router.dispose();
  assert.ok(!(html + logLines.join("\n")).includes(THEIR_KEY.slice(8)));

  return { redirectedTo: null, html };
}

describe("a signed-in visitor opens an app's top-up link", () => {
  test("the account choice keeps the promo code through the key-free redirect", async () => {
    const { html } = await open({ license_key: THEIR_KEY, code: "SAVE10" });
    assert.ok(html.includes('href="/en/user/dashboard?code=SAVE10"'));
  });

  test("another account's key: both accounts are named, with two ways on", async () => {
    for (const name of ["license_key", "id"]) {
      const { html } = await open({ [name]: THEIR_KEY });

      for (const text of [
        "j***@example.test",
        "HW-THEI…",
        "me@example.test",
        EN.otherAccount,
        EN.switch,
        EN.stay,
      ]) {
        assert.ok(html.includes(text), text);
      }
      assert.ok(!html.includes("jane@"));
      assert.ok(html.includes('href="/en/user/dashboard"'));
    }
  });

  test("the address shown is the one its owner signs in with", async () => {
    await setEmail("them", "new@example.test");

    assert.ok((await open({ license_key: THEIR_KEY })).html.includes("n***@example.test"));
  });

  test("a key in lower case or with spaces is handled like the usual spelling", async () => {
    for (const name of ["license_key", "id"]) {
      for (const spell of [
        (key: string) => key.toLowerCase(),
        (key: string) => ` ${key} `,
        (key: string) => `\t${key.toLowerCase()}\n`,
      ]) {
        counted.clear();
        assert.equal(
          (await open({ [name]: spell(MY_KEY) })).redirectedTo,
          SIGN_IN,
        );
        const { html } = await open({ [name]: spell(THEIR_KEY) });

        assert.ok(html.includes("j***@example.test"));
        assert.ok(
          (await open({ [name]: spell(UNKNOWN_KEY) })).html.includes(
            EN.unconfirmed,
          ),
        );
      }
    }
  });

  test("their own key goes straight to their dashboard", async () => {
    assert.equal((await open({ license_key: MY_KEY })).redirectedTo, SIGN_IN);
  });

  test("a key their dashboard lists by its address is theirs", async () => {
    await db
      .update(schema.accountKeys)
      .set({ userId: "them", email: " Me@Example.test" })
      .where(eq(schema.accountKeys.key, MY_KEY));

    assert.equal((await open({ license_key: MY_KEY })).redirectedTo, SIGN_IN);
  });

  test("an unknown key asks in neutral words", async () => {
    for (const key of [UNKNOWN_KEY, "HW-\0"]) {
      const { html } = await open({ license_key: key });

      assert.ok(html.includes(EN.unconfirmed));
      assert.ok(html.includes("me@example.test"));
      assert.ok(!html.includes(EN.linkAccount));
      assert.ok(!html.includes("HW-NONE"));
    }
  });

  test("the page's own URL: signed out, or signed in as the link's account", async () => {
    const { redirectedTo } = await visit({ license_key: THEIR_KEY }, "en");
    const account = new URL(redirectedTo!, "http://x").searchParams.get("account")!;

    visitor = { id: "them", email: "jane@example.test" };
    assert.equal((await visit({ account }, "en")).redirectedTo, SIGN_IN);
    visitor = null;
    assert.equal((await visit({ account }, "en")).redirectedTo, SIGN_IN);
  });

  test("an account id nobody has asks in neutral words", async () => {
    for (const account of ["x", "3f0e4c1a-0000-4000-8000-000000000000"]) {
      assert.ok((await visit({ account }, "en")).html.includes(EN.unconfirmed));
    }
  });

  test("a link with a key is counted once, without the key; other links are not", async () => {
    const event = 'log {"event":"credits_page.key_link"}';

    for (const name of ["license_key", "id"]) {
      for (const who of [visitor, null]) {
        visitor = who;
        logLines.length = 0;
        await open({ [name]: THEIR_KEY });
        assert.deepEqual(logLines, [event]);
      }
      visitor = { id: "me", email: "me@example.test" };
    }
    logLines.length = 0;
    await open({ account: "unknown" });
    await open({ device_id: "device" });
    assert.deepEqual(logLines, []);
  });

  test("a link with the id of the key's row opens the same page as the key", async () => {
    const { html } = await open({ account: (await L.findAccountByKey(THEIR_KEY))!.id });

    assert.ok(html.includes("j***@example.test"));
    assert.equal(html, (await open({ license_key: THEIR_KEY })).html);
  });

  test("signed out: to the sign-in page, and nothing is looked up", async () => {
    visitor = null;

    assert.equal((await open({ license_key: THEIR_KEY })).redirectedTo, SIGN_IN);
    assert.equal(counted.size, 0);
  });
});

describe("guessing keys", () => {
  const isNamed = async () =>
    (await open({ license_key: THEIR_KEY })).html.includes("j***@");

  test("past the limit, a real key looks like an unknown one", async () => {
    for (let i = 0; i < 10; i++) await open({ license_key: UNKNOWN_KEY });
    const refused = await open({ license_key: THEIR_KEY });

    assert.equal(refused.html, (await open({ license_key: UNKNOWN_KEY })).html);
  });

  test("neither a new account nor a new address gets a fresh budget", async () => {
    for (let i = 0; i < 10; i++) assert.equal(await isNamed(), true);
    clientIP = "203.0.113.2";
    assert.equal(await isNamed(), false);
    clientIP = "203.0.113.1";
    visitor = { id: "third", email: "third@example.test" };
    assert.equal(await isNamed(), false);
  });

  test("a failed lookup asks, and logs no key", async () => {
    const real = db.query.accountKeys.findFirst;
    db.query.accountKeys.findFirst = (() => {
      throw new Error("database is down");
    }) as never;
    try {
      const { html } = await open({ license_key: THEIR_KEY });

      assert.ok(html.includes(EN.unconfirmed));
    } finally {
      db.query.accountKeys.findFirst = real;
    }
    assert.match(logLines.join("\n"), /Account link lookup failed/);
  });
});

test("every locale asks in its own words", async () => {
  for (const locale of localeCodes) {
    const copy = messagesOf(locale).switchAccount;

    visitor = { id: `v-${locale}`, email: "me@example.test" };
    clientIP = `198.51.100.${localeCodes.indexOf(locale) + 1}`;
    assert.deepEqual(Object.keys(copy), Object.keys(EN), locale);
    const { html } = await open({ license_key: THEIR_KEY }, locale);

    for (const name of ["title", "otherAccount", "linkAccount", "currentAccount", "switch", "stay", "switchHelp"]) {
      assert.ok(html.includes(copy[name]), `${locale}: ${name}`);
      if (locale !== "en") assert.notEqual(copy[name], EN[name], `${locale}: ${name}`);
    }
  }
});
