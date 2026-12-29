/**
 * Run after cf:build with Playwright and its Chromium browser installed.
 *   node tests/portal-browser.mjs
 *   node tests/portal-browser.mjs --reference <directory-with-old-build>
 *
 * Each run starts a disposable local Worker with a fresh D1 database, mail
 * capture and fake Stripe. The reference run takes the same screenshots.
 * The current build also completes the mutations and tests session expiry.
 */
import { parseArgs } from "node:util";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { createRequire } from "node:module";
import { createHash } from "node:crypto";
import assert from "node:assert/strict";
import { mkdtempSync } from "node:fs";
import { withWorker } from "./http/worker.mjs";
import { seed, mailbox } from "./http/fixtures.mjs";
import { fakeServices } from "./http/outbound.mjs";
const { chromium } = createRequire(import.meta.url)("playwright");
const {
  values: { reference, port },
} = parseArgs({
  options: {
    reference: { type: "string" },
    port: { type: "string", default: "8792" },
  },
});
const stripe = fakeServices();
const dir = mkdtempSync(join(tmpdir(), "portal-browser-"));
console.log("Screenshots in", dir);
await withWorker(
  resolve(reference ?? "."),
  Number(port),
  stripe.outbound,
  async (ctx) => {
    const { origin, sql } = ctx;
    const { user, admin, foreign } = await seed(ctx);
    await sql(
      "update account_keys set stripe_customer_id='cus_user' where id=?",
      user.keyId,
    );
    await sql(
      "update account_keys set stripe_session_id='cs_bundle' where id=?",
      foreign.keyId,
    );
    await sql(
      "update credit_grants set source_type='license_bundle',source_id='cs_bundle' where id=?",
      foreign.grant,
    );
    await sql(
      "insert into device_validations(id,license_key_id,device_id,device_name,created_at,last_validated_at) values('one',?,'device','Laptop',?,?)",
      user.keyId,
      Date.now(),
      Date.now(),
    );
    // Stabilize only the visible hints and sort order. The keys remain random.
    for (const [i, person] of [user, foreign, admin].entries()) {
      const key = person.name.toUpperCase().padEnd(7, "-") + person.key;
      await sql(
        "update account_keys set key=?, key_hint=?, key_hash=?,created_at=? where id=?",
        key,
        key.slice(0, 7),
        createHash("sha256").update(key).digest("hex"),
        1790000000000 + i * 10000,
        person.keyId,
      );
    }
    const browser = await chromium.launch();
    const errors = [];
    let page;
    const wait = (ms) => page.waitForTimeout(ms);
    const button = (name) => page.getByRole("button", { name, exact: true });
    const txt = (t) => page.getByText(t, { exact: true }).first();
    const snap = async (name) => {
      await page.mouse.move(1, 1);
      await page.evaluate(async () => {
        await document.fonts.ready;
        window.scrollTo(0, document.body.scrollHeight);
      });
      await wait(350);
      await page.evaluate(() => window.scrollTo(0, 0));
      await wait(1400);
      await page.screenshot({
        path: join(dir, name + ".png"),
        fullPage: true,
        animations: "disabled",
        caret: "hide",
      });
      console.log("captured", name);
    };
    async function tab(width) {
      const context = await browser.newContext({
        viewport: { width, height: width === 390 ? 844 : 900 },
        locale: "en-US",
        timezoneId: "UTC",
        colorScheme: "dark",
      });
      await context.route("**/*", (route) => {
        const u = new URL(route.request().url());
        return u.origin === origin || u.protocol === "data:"
          ? route.continue()
          : route.fulfill({ status: 200, body: "" });
      });
      page = await context.newPage();
      page.setDefaultTimeout(20000);
      page.on("pageerror", (e) =>
        errors.push("pageerror " + e.message.slice(0, 180)),
      );
      page.on("console", (e) => {
        if (e.type() === "error" || /hydration|did not match/i.test(e.text()))
          errors.push(e.type() + " " + e.text().slice(0, 180));
      });
      page.on("response", (r) => {
        if (r.status() >= 400)
          console.log(r.status(), new URL(r.url()).pathname);
      });
    }
    const goto = async (path) => {
      const r = await page.goto(origin + path);
      assert.equal(r.status(), 200, path);
    };
    const login = async (who) => {
      const mail = mailbox();
      await page.locator("#email").fill(who.email);
      await button("Send Magic Link").click();
      await txt("We sent a magic link to").waitFor();
      const { text } = await mail();
      const url = text.match(/https?:\/\/[^\s]+/)[0];
      assert.equal(new URL(url).origin, origin);
      await page.goto(url);
      await page.waitForURL("**/en/user/dashboard");
      await button("Sign Out").waitFor();
      console.log("magic link verified", who.name);
    };
    const adminPage = async (title) => {
      if (page.viewportSize().width === 390) await button("Open menu").click();
      await page.getByRole("link", { name: title, exact: true }).last().click();
      await page.waitForURL("**/user/" + title.toLowerCase());
      await txt(user.email).waitFor();
    };
    try {
      for (const width of [390, 1280]) {
        await tab(width);
        await goto("/en/user/sign-in");
        await snap("signin-" + width);
        await login(user);
        await button("Stripe Portal").waitFor();
        await snap("dashboard-" + width);
        const userPage = page;
        await tab(width);
        await goto("/en/user/sign-in");
        await wait(750);
        await login(admin);
        await adminPage("Devices");
        await snap("devices-" + width);
        await adminPage("Customers");
        await button("Refund").waitFor();
        await snap("customers-" + width);
        await button("Refund").click();
        await button("Refund Only").waitFor();
        await snap("refund-" + width);
        await button("Close").click();
        await wait(450);
        await button("Grant Account Key").click();
        await button("Grant").waitFor();
        await snap("grant-" + width);
        if (width === 1280 && !reference) {
          await page
            .getByPlaceholder("user@example.com")
            .fill("granted@example.test");
          await button("Grant").click();
          await page.getByText("Account Key granted to").first().waitFor();
          assert.equal(
            (
              await sql(
                "select id from account_keys where email='granted@example.test'",
              )
            ).length,
            1,
          );
          await button("Refund").click();
          await button("Refund Only").click();
          await page.getByText("Refund processed successfully").waitFor();
          assert(stripe.calls.some((c) => c.route === "POST /v1/refunds"));
          await wait(1800);
          await page.goBack();
          await page.waitForURL("**/user/devices");
          await button("Sign Out").click();
          await page.waitForURL("**/user/sign-in");
          console.log("grant, refund, Back, sign out passed");
          page = userPage;
          const popup = page.waitForEvent("popup");
          await button("Stripe Portal").click();
          const billing = await popup;
          await billing.waitForURL("https://billing.example.test/manage");
          await billing.close();
          assert(
            stripe.calls.some(
              (c) => c.route === "POST /v1/billing_portal/sessions",
            ),
          );
          await button("Add a new key").click();
          await button("Add key").click();
          await button("I've saved it").click();
          await page.waitForFunction(
            () =>
              [...document.querySelectorAll("button")].filter(
                (b) => b.textContent.trim() === "Rotate key",
              ).length === 2,
          );
          await button("Rotate key").first().click();
          await page
            .getByRole("group")
            .getByRole("button", { name: "Rotate key" })
            .click();
          await button("I've saved it").click();
          await wait(600);
          await button("Delete key").first().click();
          await page
            .getByRole("group")
            .getByRole("button", { name: "Delete key" })
            .click();
          await page
            .getByText("Key deleted.", { exact: false })
            .first()
            .waitFor();
          assert.equal(
            (
              await sql(
                "select id from account_keys where user_id=? and status='granted'",
                user.id,
              )
            ).length,
            1,
          );
          console.log("billing, issue, rotate, delete passed");
          await sql(
            "update session set expires_at=? where user_id=?",
            Date.now() - 10000,
            user.id,
          );
          // Better Auth throttles focus rechecks for five seconds.
          await wait(5500);
          await page.evaluate(() => {
            document.dispatchEvent(new Event("visibilitychange"));
            window.dispatchEvent(new Event("focus"));
            window.dispatchEvent(new Event("online"));
          });
          await page.waitForURL("**/user/sign-in?returnTo=*");
          console.log("expired session left dashboard");
          await goto("/en");
          await page.locator('[title="Switch language"]').first().click();
          await txt("Deutsch").click();
          await page.waitForURL("**/de");
          await page.locator("html[lang=de]").waitFor();
          assert.equal(await page.locator("html").getAttribute("lang"), "de");
          await goto("/de/user/sign-in");
          await wait(500);
          assert.equal(await page.locator("html").getAttribute("lang"), "de");
          console.log("language switch passed");
        }
        await userPage.context().close();
        if (!page.isClosed()) await page.context().close();
      }
      stripe.check();
    } finally {
      await browser.close();
    }
    assert.deepEqual(errors, []);
    console.log("No console, page or hydration errors");
  },
);
