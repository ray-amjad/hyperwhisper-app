/**
 * `/[locale]/credits` with a repeated query parameter (#2061).
 *
 * Read the first value even when an app repeats a parameter.
 */
import { loaderArgs } from "./loader-args";
import assert from "node:assert/strict";
import test from "node:test";

import { moduleMock, moduleUrl } from "./module-mock";

// Signed out. `credits-switch-account.test.ts` covers a signed-in visitor.
moduleMock.module(moduleUrl("../src/lib/auth.ts"), {
  namedExports: { getPortalSession: async () => null },
});
moduleMock.module(moduleUrl("../src/lib/account-link.ts"), {
  namedExports: {
    findLinkedAccount: async () => assert.fail("no lookup when signed out"),
    describeLinkedAccount: async () => assert.fail("no lookup when signed out"),
  },
});

type SearchParams = Record<string, string | string[] | undefined>;

async function renderCredits(searchParams: SearchParams) {
  const { loader } = await import("../app/routes/marketing/credits");
  const args = loaderArgs({ locale: "en" });
  for (const [key, values] of Object.entries(searchParams)) {
    for (const value of [values ?? []].flat())
      args.url.searchParams.append(key, value);
  }
  try {
    const result = await loader(args);
    assert.equal(result.locale, "en");
    assert.deepEqual(Object.keys(result).sort(), ["locale", "metadata"]);
    return { redirectedTo: null };
  } catch (error) {
    if (!(error instanceof Response)) throw error;
    assert.equal(error.status, 307);
    const redirectedTo = error.headers.get("location");
    assert.ok(redirectedTo);
    return { redirectedTo };
  }
}

/** The key is dropped here: it opens nothing on the website. */
const SIGN_IN = "/en/user/sign-in?returnTo=/en/user/dashboard";

test("the guest purchase page receives the first promo code", async () => {
  const { loader } = await import("../app/routes/marketing/credits");
  const args = loaderArgs({ locale: "en" });
  args.url.search = "?code=SAVE10&code=OTHER";
  const page = await loader(args);
  assert.ok("code" in page && page.code === "SAVE10");
});

test("sign-in returns to a dashboard with the code alone, never the key", async () => {
  const { redirectedTo } = await renderCredits({ license_key: "HW-A", code: "SAVE10&x=y" });
  assert.ok(redirectedTo);
  const target = new URL(redirectedTo, "https://example.test");
  assert.equal(target.pathname, "/en/user/sign-in");
  assert.deepEqual([...target.searchParams], [["returnTo", "/en/user/dashboard?code=SAVE10%26x%3Dy"]]);
});

test("a repeated license_key redirects to sign-in without the key, not a 500", async () => {
  const result = await renderCredits({ license_key: ["HW-A", "HW-B"] });
  assert.equal(result.redirectedTo, SIGN_IN);
});

test("a repeated id redirects to sign-in without the key, not a 500", async () => {
  const result = await renderCredits({ id: ["HW-A", "HW-B"] });
  assert.equal(result.redirectedTo, SIGN_IN);
});

test("a repeated parameter whose first value is not a key shows the purchase page", async () => {
  const result = await renderCredits({ id: ["x", "y"] });
  assert.equal(result.redirectedTo, null);
});

test("a key in any case, with spaces, never gets a page (#2936)", async () => {
  for (const key of ["hw-kbbb-3456-789a-bbbb", "Hw-A", " HW-A", "\thw-a "]) {
    for (const params of [
      { license_key: key },
      { id: key },
      // Beside a value that is not a key, the key is still in the address.
      { id: "x", license_key: key },
      { id: "", license_key: key },
      { license_key: ["x", key] },
    ]) {
      assert.equal(
        (await renderCredits(params)).redirectedTo,
        SIGN_IN,
        JSON.stringify(params),
      );
    }
  }
});

test("single values behave as before", async () => {
  assert.equal(
    (await renderCredits({ license_key: "HW-A" })).redirectedTo,
    SIGN_IN,
  );
  assert.equal(
    (await renderCredits({ id: "HW-ID", license_key: "HW-LK" })).redirectedTo,
    SIGN_IN,
  );
  assert.equal((await renderCredits({})).redirectedTo, null);
});
