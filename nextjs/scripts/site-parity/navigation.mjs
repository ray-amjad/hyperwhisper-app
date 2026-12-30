// Run against the local production build with Playwright and Chromium installed.
import assert from "node:assert/strict";
import { createRequire } from "node:module";

const { chromium } = createRequire(import.meta.url)("playwright");
const origin = "http://localhost:8791";
const browser = await chromium.launch();
try {
  for (const width of [1280, 390]) {
    const errors = [];
    async function waitForLink(page, target) {
      // A lazy article can still be hydrating after the router and header
      // are ready. Wait for the actual link to have a React click handler.
      await page.waitForFunction((href) => {
        const link = document.querySelector(`a[href="${href}"]`);
        return (
          window.__reactRouterDataRouter?.state.initialized &&
          link &&
          Object.keys(link).some(
            (key) =>
              key.startsWith("__reactProps") &&
              typeof link[key]?.onClick === "function",
          )
        );
      }, target);
    }
    async function open(path, target) {
      const page = await browser.newPage({ viewport: { width, height: 900 } });
      page.on("pageerror", (e) => errors.push(e.message));
      page.on("console", (e) => {
        if (
          e.type() === "error" &&
          !e.text().startsWith("Failed to load resource:")
        )
          errors.push(e.text());
      });
      await page.route("**/*", (route) =>
        new URL(route.request().url()).origin === origin
          ? route.continue()
          : route.fulfill({ body: "" }),
      );
      await page.goto(origin + path, { waitUntil: "networkidle" });
      await waitForLink(page, target);
      return page;
    }
    for (const [source, target] of [
      ["/en", "/en/user"],
      ["/en/purchase-success?type=credits", "/en/user/dashboard"],
    ]) {
      const page = await open(source, target);
      await page.locator(`a[href="${target}"]:visible`).first().click();
      await page.waitForURL(
        origin + "/en/user/sign-in?returnTo=" + encodeURIComponent(target),
      );
      await page.locator('input[type="email"]').first().waitFor();
      console.log(width, source, "reached sign-in");
      await page.close();
    }

    // Hold the real import until the visitor has typed in a form.
    for (const [path, source, asset] of [
      ["/en/user/sign-in", null, "module"],
      ["/en/credits", null, "module"],
      ["/en", null, "module"],
      ["/en/support", "/en", "support"],
      ["/docs/models", "/docs", "models"],
    ]) {
      const page = await browser.newPage({ viewport: { width, height: 900 } });
      page.on("pageerror", (e) => errors.push(e.message));
      page.setDefaultTimeout(10000);
      const documents = [];
      const held = Promise.withResolvers();
      const timeout = setTimeout(
        () => held.reject(new Error("Import did not start: " + path)),
        15000,
      );
      await page.route("**/*", async (route) => {
        const request = route.request();
        const url = new URL(request.url());
        if (url.origin !== origin) return route.fulfill({ body: "" });
        if (request.isNavigationRequest()) documents.push(url.pathname);
        if (!source && url.pathname.startsWith("/assets/posthog-client-")) {
          // Exercise the optional import even in builds without analytics.
          const response = await route.fetch();
          const body = (await response.text()).replace(
            "NEXT_PUBLIC_POSTHOG_KEY:void 0",
            'NEXT_PUBLIC_POSTHOG_KEY:"enabled"',
          );
          return route.fulfill({ response, body });
        }
        if (
          url.pathname.startsWith(`/assets/${asset}-`) &&
          url.pathname.endsWith(".js")
        ) {
          held.resolve(route);
          return;
        }
        return route.continue();
      });
      await page.goto(origin + (source ?? path), {
        waitUntil: "domcontentloaded",
      });
      await page.waitForFunction(
        () => window.__reactRouterDataRouter?.state.initialized,
      );
      const click = (href) =>
        page
          .locator(`a[href="${href}"]`)
          .first()
          .evaluate((a) => a.click());
      if (source) {
        await waitForLink(page, path);
        await click(path);
      }
      const delayed = await held.promise.finally(() => clearTimeout(timeout));
      if (source) await click("/en/user");
      if (path === "/en") await click("/en/download?platform=windows");
      const email = page.locator('input[type="email"]:visible').first();
      await email.fill("typing@example.test");
      const before = [...documents];
      await delayed.fulfill({ status: 404 });
      await page.waitForTimeout(500);
      assert.deepEqual(documents, before, path);
      assert.equal(await email.inputValue(), "typing@example.test");
      console.log(width, path, "kept typed email");
      await page.close();
    }

    // A redirect to a resource must leave the page router, even if a
    // client navigation started it. Check the actual document response.
    const resource = await open("/en", "/en/user");
    const [models] = await Promise.all([
      resource.waitForResponse(
        (r) =>
          r.url() === origin + "/models" && r.request().isNavigationRequest(),
      ),
      resource.evaluate(() => {
        void window.__reactRouterDataRouter.navigate("/models/");
      }),
    ]);
    assert.equal(models.status(), 200);
    assert.match(models.headers()["content-type"], /^application\/json/);
    await resource.close();

    for (const [source, target, asset, persistent] of [
      ["/docs", "/docs/models", "models", false],
      ["/docs", "/docs/models", "models", true],
      ["/en", "/en/support", "support", false],
      ["/en", "/en/support", "support", true],
    ]) {
      const page = await open(source, target);
      let failures = 0;
      let blocked = persistent;
      const documents = [];
      page.on("request", (request) => {
        if (request.isNavigationRequest()) documents.push(request.url());
      });
      await page.route(`**/assets/${asset}-*.js`, (route) =>
        failures++ === 0 || blocked
          ? route.fulfill({ status: 404 })
          : route.continue(),
      );
      // The documentation sidebar is collapsed on small screens.
      await Promise.all([
        page.waitForEvent("domcontentloaded"),
        page
          .locator(`a[href="${target}"]`)
          .first()
          .evaluate((link) => link.click()),
      ]);
      // A missing route module prevents the reloaded router from starting.
      if (persistent && asset === "support") await page.waitForLoadState("networkidle");
      else
        await page.waitForFunction(
          () => window.__reactRouterDataRouter?.state.initialized,
        );
      if (persistent) {
        await page.waitForTimeout(1000);
        assert.ok(failures >= 2);
        assert.equal(
          await page.evaluate(() => sessionStorage.getItem("chunk-retry")),
          target,
        );
      } else {
        await page.waitForFunction(
          () => sessionStorage.getItem("chunk-retry") === null,
          null,
          { timeout: 5000 },
        );
      }
      assert.equal(page.url(), origin + target);
      assert.ok(failures > 0);
      assert.deepEqual(documents, [origin + target]);
      assert.doesNotMatch(
        await page.locator("body").innerText(),
        /Something went wrong/,
      );
      console.log(width, target, persistent ? "kept server HTML" : "recovered");
      if (persistent) {
        blocked = false;
        await page.goto(origin + source, { waitUntil: "networkidle" });
        await waitForLink(page, target);
        documents.length = 0;
        await page
          .locator(`a[href="${target}"]`)
          .first()
          .evaluate((link) => link.click());
        await page.waitForURL(origin + target);
        await page.waitForFunction(
          () => sessionStorage.getItem("chunk-retry") === null,
          null,
          { timeout: 5000 },
        );
        assert.deepEqual(documents, []);
        console.log(width, target, "cleared retry on client navigation");
      }
      if (persistent || asset === "support") {
        await page.goto(origin + source, { waitUntil: "networkidle" });
        await waitForLink(page, target);
        failures = 0;
        documents.length = 0;
        await Promise.all([
          page.waitForEvent("domcontentloaded"),
          page
            .locator(`a[href="${target}"]`)
            .first()
            .evaluate((link) => link.click()),
        ]);
        await page.waitForFunction(
          () => sessionStorage.getItem("chunk-retry") === null,
        );
        assert.deepEqual(documents, [origin + target]);
        assert.equal(failures, 2);
        console.log(width, target, "recovered again in the same tab");
      }
      await page.close();
    }
    assert.deepEqual(errors, []);
  }
} finally {
  await browser.close();
}
