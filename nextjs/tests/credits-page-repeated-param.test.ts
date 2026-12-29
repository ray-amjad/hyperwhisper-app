/**
 * `/[locale]/credits` with a repeated query parameter (#2061).
 *
 * Read the first value even when an app repeats a parameter.
 */
import { loaderArgs } from "./loader-args";
import assert from "node:assert/strict";
import test from "node:test";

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
