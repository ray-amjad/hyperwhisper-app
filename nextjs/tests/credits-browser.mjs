// Run with the previous build serving localhost:8787 and the new port free.
// Both builds use local data. Stripe, email and appcast calls stay local too.
import assert from "node:assert/strict";
import { createRequire } from "node:module";
import { parseArgs } from "node:util";
import { screenPath } from "./http/adapter.mjs";
import { withWorker } from "./http/worker.mjs";
import { hash, mailbox, seed } from "./http/fixtures.mjs";
import { checkoutUrl, fakeServices } from "./http/outbound.mjs";

const { chromium } = createRequire(import.meta.url)("playwright");
const { values } = parseArgs({
  options: {
    port: { type: "string", default: "8791" },
    reference: { type: "string" },
  },
});
const stripe = fakeServices();
await withWorker(
  values.reference ?? ".",
  Number(values.port),
  stripe.outbound,
  async (ctx) => {
    const { origin, sql } = ctx;
    const browser = await chromium.launch();
    try {
      for (const width of [1280, 390]) {
        const { user, foreign } = await seed(ctx);
        const key = "HW-" + foreign.key.toUpperCase();
        await sql(
          "update account_keys set key=?, key_hash=?, key_hint=? where id=?",
          key,
          hash(key),
          key.slice(0, 7),
          foreign.keyId,
        );
        const page = await browser.newPage({
          viewport: { width, height: width === 390 ? 844 : 900 },
        });
        page.setDefaultTimeout(15000);
        const errors = [];
        page.on("pageerror", (e) => errors.push(e.message));
        page.on("console", (e) => {
          if (e.type() === "error" || /hydration|did not match/i.test(e.text()))
            errors.push(e.text());
        });
        await page.route("**/*", (route) =>
          new URL(route.request().url()).origin === origin
            ? route.continue()
            : route.fulfill({ status: 200, body: "" }),
        );
        const goto = (path) =>
          page.goto(origin + path, { waitUntil: "networkidle" });
        const button = (name) =>
          page.getByRole("button", { name, exact: true });
        const email = page.locator("input[type=email]:visible").first();
        await goto("/en/checkout?code=one&code=two");
        assert.equal(page.url(), origin + "/en/credits?code=one");
        assert(await button("Continue to checkout").isDisabled());
        await email.fill("guest@example.test");
        await page.getByRole("button", { name: /\$10\b/ }).click();
        const checkout = page.waitForRequest("**/api/checkout/credits");
        await button("Continue to checkout").click();
        assert.deepEqual((await checkout).postDataJSON(), {
          email: "guest@example.test",
          amount: 10,
          code: "one",
        });
        await page.waitForURL(checkoutUrl);
        const lookup = stripe.calls.shift();
        assert.equal(lookup.route, "GET /v1/promotion_codes");
        assert.equal(new URLSearchParams(lookup.query).get("code"), "one");
        const call = stripe.calls.pop();
        assert.equal(call.route, "POST /v1/checkout/sessions");
        const fields = new URLSearchParams(call.body);
        assert.equal(fields.get("discounts[0][promotion_code]"), "promo_one");
        assert.equal(fields.has("allow_promotion_codes"), false);
        assert.equal(fields.get("customer_email"), "guest@example.test");
        assert.equal(fields.get("metadata[credit_amount]"), "10000");
        assert.equal(fields.get("metadata[account_key_id]"), null);
        console.log(width, "guest checkout passed");

        const link = "/en/checkout?id=" + key.toLowerCase();
        await goto(link);
        assert.equal(new URL(page.url()).pathname, "/en/user/sign-in");
        const [name, value] = user.cookie.split("=");
        await page.context().addCookies([{ name, value, url: origin }]);
        await goto("/en/credits?license_key=hw-unknown");
        await page.getByText(/We could not confirm/).waitFor();
        assert.equal(new URL(page.url()).search, "?account=unknown");
        const question = async () => {
          await goto(link);
          assert.equal(
            page.url(),
            origin + "/en/credits?account=" + foreign.keyId,
          );
          await page
            .getByRole("heading", {
              name: "Which account do you want to top up?",
            })
            .waitFor();
          const text = await page.locator("body").innerText();
          for (const fact of [
            "f***@example.test",
            key.slice(0, 7) + "…",
            user.email,
          ])
            assert(text.includes(fact), fact);
          assert(!text.includes(foreign.email));
          assert(
            !(await page.content()).toLowerCase().includes(key.toLowerCase()),
          );
          assert(
            !(await page.evaluate(() => JSON.stringify(history.state)))
              .toLowerCase()
              .includes(key.toLowerCase()),
          );
        };
        await question();
        await page.getByRole("link", { name: "Stay on this account" }).click();
        await page.waitForURL(origin + "/en/user/dashboard");
        await button("Sign Out").waitFor();
        await question();
        await button("Switch account").click();
        await page.waitForURL(
          origin + "/en/user/sign-in?returnTo=/en/user/dashboard",
        );
        await email.waitFor();
        assert.deepEqual(
          await sql("select id from session where user_id=?", user.id),
          [],
        );
        assert.deepEqual(stripe.calls, []);
        console.log(width, "signed out, unconfirmed, stay and switch passed");
        await page.close();

        if (!values.reference) {
          // Serve the previous document and its real chunks at the new origin.
          // The hydrated tab's API requests go directly to the new Worker.
          const tab = await browser.newPage({
            viewport: { width, height: 900 },
          });
          tab.on("pageerror", (e) => errors.push(e.message));
          let scripts = 0;
          await tab.route("**/*", async (route) => {
            const req = route.request();
            const url = new URL(req.url());
            if (url.origin !== origin) return route.fulfill({ body: "" });
            if (url.pathname.startsWith("/api/")) return route.continue();
            url.port = "8787";
            const response = await route.fetch({ url: url.href });
            if (
              req.resourceType() === "script" &&
              url.pathname.startsWith("/_next/static/") &&
              response.ok()
            )
              scripts++;
            await route.fulfill({ response });
          });
          await tab.goto(origin + "/en", { waitUntil: "networkidle" });
          assert(scripts > 0);
          await tab
            .locator('a[href="/en/download?platform=windows"]')
            .first()
            .evaluate((a) => a.click());
          const input = tab.locator("input[type=email]:visible").first();
          const mail = mailbox();
          const address = "download-" + width + "@example.test";
          await input.fill(address);
          const submitted = tab.waitForResponse(
            origin + screenPath("download.recordDownload", true),
          );
          await input.press("Enter");
          const response = await submitted;
          assert.equal(response.status(), 200);
          assert.equal((await response.json()).result.data.json.success, true);
          await tab.waitForURL("**/en/download?platform=windows");
          assert.deepEqual(
            await sql("select email from emails where email=?", address),
            [{ email: address }],
          );
          const welcome = await mail();
          assert.doesNotMatch(welcome.html + welcome.text, /loom\.com/);
          console.log(
            width,
            "old tab submitted through the adapter using",
            scripts,
            "reference scripts",
          );
          // The URL changes before the previous client finishes loading the download page.
          await tab.getByText("Download for ARM64", { exact: true }).waitFor();
          await tab.unrouteAll({ behavior: "wait" });
          await tab.close();
        }
        assert.deepEqual(errors, []);
        stripe.check();
      }
    } finally {
      await browser.close();
    }
  },
);
