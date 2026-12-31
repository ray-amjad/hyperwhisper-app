/**
 * `/[locale]/checkout` with a repeated query parameter (#2181).
 *
 * Read the first value even when an app repeats a parameter.
 */
import { loaderArgs } from "./loader-args";
import assert from "node:assert/strict";
import test from "node:test";

type SearchParams = Record<string, string | string[] | undefined>;

async function renderCheckout(searchParams: SearchParams) {
  const { loader } = await import("../app/routes/marketing/checkout");
  const args = loaderArgs({ locale: "en" });
  for (const [key, values] of Object.entries(searchParams)) {
    for (const value of [values ?? []].flat())
      args.url.searchParams.append(key, value);
  }
  try {
    await loader(args);
    assert.fail("checkout must redirect");
  } catch (error) {
    if (!(error instanceof Response)) throw error;
    assert.equal(error.status, 307);
    const redirectedTo = error.headers.get("location");
    assert.ok(redirectedTo);
    return redirectedTo;
  }
}

test("a repeated license_key, id and code forward only their first values", async () => {
  assert.equal(
    await renderCheckout({
      license_key: ["HW-A", "HW-B"],
      code: ["PROMO-1", "PROMO-2"],
    }),
    "/en/credits?license_key=HW-A&code=PROMO-1",
  );
  assert.equal(
    await renderCheckout({
      id: ["HW-ID-1", "HW-ID-2"],
      license_key: ["HW-LK-1", "HW-LK-2"],
      code: ["PROMO-1", "PROMO-2"],
    }),
    "/en/credits?license_key=HW-ID-1&code=PROMO-1",
  );
});

test("single values behave as before", async () => {
  assert.equal(
    await renderCheckout({ license_key: "HW-A", code: "PROMO" }),
    "/en/credits?license_key=HW-A&code=PROMO",
  );
  // `id` (the legacy macOS link) still wins over `license_key`.
  assert.equal(
    await renderCheckout({ id: "HW-ID", license_key: "HW-LK" }),
    "/en/credits?license_key=HW-ID",
  );
  assert.equal(await renderCheckout({}), "/en/credits");
});
