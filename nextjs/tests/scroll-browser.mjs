// Run after npm run cf:build with Playwright and Chromium installed.
//   node tests/scroll-browser.mjs
import assert from "node:assert/strict";
import { createRequire } from "node:module";
import { fakeServices } from "./http/outbound.mjs";
import { withWorker } from "./http/worker.mjs";

const { chromium } = createRequire(import.meta.url)("playwright");
const port = 8794;
const origin = `http://127.0.0.1:${port}`;

async function checkAnchor(page, reducedMotion) {
  await page.emulateMedia({ reducedMotion });
  await page.goto(origin + "/en");
  await page.waitForFunction(() => history.scrollRestoration === "manual");
  const mobile = page.viewportSize().width === 390;
  if (mobile) await page.locator("[data-hw-menu-toggle]").click();
  const link = page.locator(
    `${mobile ? "ul[data-open]" : "nav"} a[href$="#cloud"]:visible`,
  );
  await page.evaluate(() => {
    window.positions = [];
    window.onscroll = () => window.positions.push(scrollY);
    window.onscrollend = () => {
      window.done = true;
    };
  });
  await link.click();
  await page.waitForFunction(
    () => location.hash === "#cloud" && scrollY > 500 && window.done,
  );
  const { positions, gap } = await page.evaluate(() => ({
    positions: window.positions,
    gap:
      document.querySelector("#cloud").getBoundingClientRect().top -
      document.querySelector("header").getBoundingClientRect().bottom,
  }));
  assert.ok(gap >= -1 && gap < 24, `anchor gap: ${gap}px`);
  const intermediate = positions.filter(
    (y) => y > 50 && y < positions.at(-1) - 50,
  );
  if (reducedMotion === "reduce") assert.deepEqual(intermediate, []);
  else assert.ok(intermediate.length > 2, `first click jumped: ${positions}`);
  console.log(reducedMotion, "first click", positions.length, "scroll events");
}

async function checkBack(page) {
  await page.goto(origin + "/en/older-versions");
  const versions = page.locator("main h3").nth(20);
  await versions.waitFor();
  await page.evaluate(() => document.fonts.ready);
  const home = page.locator('nav a[href="/en"]').first();
  // Warm the destination before measuring a quick round trip.
  await home.click();
  await page.locator("#cloud").waitFor();
  await page.goBack();
  await versions.waitFor();
  for (const delay of [0, 700]) {
    await page.waitForTimeout(500);
    const start = await page.evaluate(() => {
      scrollTo({ top: 3500, behavior: "instant" });
      window.positions = [];
      window.onscroll = () => window.positions.push(scrollY);
      window.onclick = () => {
        window.clicked = performance.now();
      };
      return scrollY;
    });
    assert.equal(start, 3500);
    await home.click();
    // Schedule Back as soon as the destination renders, without another
    // round trip through Playwright.
    const result = await page.waitForFunction((pause) => {
      if (!document.getElementById("cloud")) return false;
      const reset = scrollY;
      if (pause) setTimeout(() => history.back(), pause);
      else history.back();
      return { reset, elapsed: Math.round(performance.now() - window.clicked) };
    }, delay);
    const { reset, elapsed } = await result.jsonValue();
    assert.equal(reset, 0, "route reset");
    await versions.waitFor();
    await page.waitForTimeout(500);
    const { y, positions } = await page.evaluate(() => ({
      y: scrollY,
      positions: window.positions,
    }));
    // The open-source banner can shift the layout by 48px.
    assert.ok(
      Math.abs(y - start) <= 50,
      `Back restored ${y}, expected ${start}`,
    );
    assert.ok(
      positions.every((p) => p === 0 || Math.abs(p - start) <= 50),
      `unexpected glide: ${positions}`,
    );
    console.log(
      "Route rendered in",
      elapsed,
      "ms, Back delay",
      delay,
      "ms",
      positions,
    );
  }
}

await withWorker(process.cwd(), port, fakeServices().outbound, async () => {
  const browser = await chromium.launch();
  try {
    for (const width of [1200, 390]) {
      const page = await browser.newPage({
        viewport: { width, height: width === 390 ? 844 : 900 },
        serviceWorkers: "block",
      });
      await page.route("**/*", (route) =>
        new URL(route.request().url()).origin === origin
          ? route.continue()
          : route.abort("blockedbyclient"),
      );
      console.log(width);
      await checkBack(page);
      await checkAnchor(page, "no-preference");
      await checkAnchor(page, "reduce");
      await page.close();
    }
  } finally {
    await browser.close();
  }
});
