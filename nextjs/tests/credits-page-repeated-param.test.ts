/**
 * `/[locale]/credits` with a repeated query parameter (#2061).
 *
 * Next passes `?license_key=HW-A&license_key=HW-B` to the page as an array.
 * The page read it as a string and called `startsWith` on it, which threw and
 * answered 500. These tests call the real page component with the shapes Next
 * hands it and read the redirect Next's `redirect()` throws, so they exercise
 * the same code path as the request.
 */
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
  const { default: CreditsPage } = await import(
    "../app/[locale]/credits/page"
  );
  try {
    await CreditsPage({
      params: Promise.resolve({ locale: "en" }),
      searchParams: Promise.resolve(searchParams),
    });
    return { redirectedTo: null };
  } catch (error) {
    // `redirect()` throws an error whose digest is
    // `NEXT_REDIRECT;<type>;<url>;<status>;`. Anything else is the bug.
    const digest = (error as { digest?: unknown }).digest;
    if (typeof digest === "string" && digest.startsWith("NEXT_REDIRECT;")) {
      return { redirectedTo: digest.split(";")[2] };
    }
    throw error;
  }
}

/** The key is dropped here: it opens nothing on the website. */
const SIGN_IN = "/en/user/sign-in?returnTo=/en/user/dashboard";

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
