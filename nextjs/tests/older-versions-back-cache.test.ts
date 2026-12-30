/**
 * #2993: a client-side Back to /older-versions remounts the page. Its list
 * used to start empty on every mount, so the browser restored the scroll
 * position against the short loading skeleton and landed thousands of pixels
 * too high. The parsed feed is now kept for the tab, so a second mount renders
 * the full list, with no skeleton, on its FIRST render, and the feed is fetched
 * again behind it so a new release appears without a reload.
 *
 * HOW. The REAL page renders through `renderToStaticMarkup`, which runs no
 * effect and drops later state updates, so `react` is mocked with the real
 * module plus a `useEffect` that records the page's effects and a `useState`
 * that keeps its values between renders of one mount. The test runs the fetch
 * effect by hand, with a stub `fetch` and a stub `DOMParser` that reads the few
 * tags the page asks for. `mount()` drops the state, so only module state
 * survives it; `rerender()` shows the same mount after its updates.
 *
 * tests/scroll-browser.mjs checks where Chromium actually lands.
 */
import assert from "node:assert/strict";
import { createRequire } from "node:module";
import test from "node:test";
import { readFileSync } from "node:fs";

import { moduleMock } from "./module-mock";

const require = createRequire(import.meta.url);
const realReact = require("react") as typeof import("react");

type Effect = () => void | (() => void);

let effects: Effect[] = [];
/** The mount's `useState` values, in call order, and the next one to read. */
let state: unknown[] = [];
let slot = 0;

moduleMock.module("react", {
  defaultExport: realReact,
  namedExports: {
    ...realReact,
    useEffect: (effect: Effect) => {
      effects.push(effect);
    },
    useState: (initial: unknown) => {
      const own = state;
      const index = slot++;

      if (!(index in own)) {
        own[index] = typeof initial === "function" ? initial() : initial;
      }

      return [
        own[index],
        (next: unknown) => {
          own[index] = typeof next === "function" ? next(own[index]) : next;
        },
      ];
    },
  },
});
moduleMock.module("use-intl", {
  namedExports: {
    useTranslations: () => (key: string) => key,
    useLocale: () => "en",
  },
});

const feed = (builds: string[]): string =>
  builds
    .map(
      (build) =>
        `<item><title>${build}</title><pubDate>Sun, 12 Oct 2025 11:52:35 +0900</pubDate><version>${build}</version><url>https://example.test/${build}.dmg</url></item>`,
    )
    .join("");

/** `querySelectorAll("item")`, then `querySelector("sparkle\\:x, x")` on each. */
class StubDOMParser {
  parseFromString(xml: string) {
    return {
      querySelectorAll: () =>
        Array.from(xml.matchAll(/<item>(.*?)<\/item>/g)).map(([, item]) => ({
          querySelector: (selector: string) => {
            const name = selector.split(", ").at(-1) ?? "";
            const text = (tag: string) =>
              item.match(new RegExp(`<${tag}>(.*?)</${tag}>`))?.[1] ?? null;

            if (name === "enclosure") {
              return {
                getAttribute: (attribute: string) =>
                  attribute === "url" ? text("url") : "1048576",
              };
            }

            return { textContent: text(name) };
          },
        })),
    };
  }
}

let body = "";
let status = 200;
let fetches = 0;

Object.assign(globalThis, {
  DOMParser: StubDOMParser,
  fetch: async () => {
    fetches += 1;

    return new Response(body, { status });
  },
});

const PAGE_PATH = "../app/routes/marketing/older-versions.tsx";

async function render(): Promise<string> {
  const { createElement } = await import("react");
  const { renderToStaticMarkup } = await import("react-dom/server");
  const { default: Page } = (await import(PAGE_PATH)) as {
    default: () => null;
  };

  effects = [];
  slot = 0;

  return renderToStaticMarkup(createElement(Page));
}

/** One mount: the first render's HTML, then the effects (as after a commit). */
async function mount(): Promise<string> {
  state = [];
  const html = await render();

  assert.ok(effects.length > 0, "the useEffect mock never bound");
  // The reveal hook's effect needs a requestAnimationFrame; only the page's
  // own effect fetches, and it is the last one the page registers.
  effects.at(-1)?.();
  await new Promise((resolve) => setTimeout(resolve, 10));

  return html;
}

/** The same mount's HTML, after the state updates its fetch made. */
const rerender = render;

const titles = (html: string): string[] =>
  Array.from(html.matchAll(/<h3[^>]*>v([^<]*)<\/h3>/g)).map((m) => m[1]);
const layerClass = (html: string, layer: string): string =>
  html.match(new RegExp(`class="(${layer} [^"]*)"`))?.[1] ?? "";

test("a feed with no versions is not kept, so the next mount asks again", async () => {
  body = "";
  assert.deepEqual(titles(await mount()), []);
  assert.deepEqual(titles(await mount()), []);
  assert.equal(fetches, 2);
});

test("a failed first fetch shows the shared error message", async (t) => {
  t.after(() => {
    status = 200;
  });
  status = 500;
  await mount();

  const { createElement } = await import("react");
  const { renderToStaticMarkup } = await import("react-dom/server");
  const { ErrorMessage } = await import("../components/ui/ErrorMessage");
  const alert = renderToStaticMarkup(createElement(ErrorMessage, null, "errorLoading"));

  assert.ok((await rerender()).includes(alert));
});

test("the second mount renders the whole list first, with no skeleton", async () => {
  body = feed(["30", "20", "10"]);
  fetches = 0;

  const first = await mount();

  assert.deepEqual(titles(first), [], "the first load starts from the skeleton");
  assert.match(layerClass(first, "t-skel-skeleton"), /\bopacity-100\b/);
  assert.equal(fetches, 1);

  const back = await mount();

  assert.deepEqual(titles(back), ["30", "20", "10"]);
  assert.match(layerClass(back, "t-skel-skeleton"), /\bopacity-0\b/);
  assert.match(layerClass(back, "t-skel-content"), /\bopacity-100\b/);
  assert.equal(await rerender(), back, "an unchanged feed changes nothing");
});

test("coming back after a release shows the kept list, then the new release", async () => {
  body = feed(["30", "20", "10"]);
  await mount();
  body = feed(["40", "30", "20", "10"]);

  assert.deepEqual(titles(await mount()), ["30", "20", "10"]);

  const refreshed = await rerender();

  assert.deepEqual(titles(refreshed), ["40", "30", "20", "10"]);
  assert.match(layerClass(refreshed, "t-skel-content"), /\bopacity-100\b/);
});

test("a failed or empty refresh keeps the kept list and shows no error", async (t) => {
  t.after(() => {
    status = 200;
  });
  body = feed(["30", "20", "10"]);
  await mount();

  for (const [nextStatus, nextBody] of [
    [500, "down"],
    [200, ""],
  ] as const) {
    status = nextStatus;
    body = nextBody;
    fetches = 0;

    const back = await mount();

    assert.ok(fetches > 0, "the refresh never ran");
    assert.deepEqual(titles(back), ["30", "20", "10"]);
    assert.equal(await rerender(), back);
  }
});

/**
 * #2964: skeleton and list share one grid cell. Without `self-start` the
 * skeleton stretched to the ~100-card list's height as it faded out, which
 * scored as a layout shift on every load.
 */
test("the skeleton layer keeps its own height when the list arrives", async () => {
  assert.match(layerClass(await mount(), "t-skel-skeleton"), /\bself-start\b/);
});

/** #2836 sibling: "macOS 14.6+" read "+macOS 14.6" on /ar and /he. */
test("the system requirement keeps its + after the number on an RTL page", async () => {
  assert.match(await mount(), /<span class="text-sm" dir="ltr">macOS /);
});

test("smooth scrolling is opt-in after route restoration, even before :target matches", () => {
  // ScrollRestoration uses scrollTo(x, y), which follows the root CSS rule.
  const css = readFileSync(new URL("../styles/globals.css", import.meta.url), "utf8");
  const smooth = [...css.matchAll(/^([^{}\n]+)\s*\{[^{}]*scroll-behavior:\s*smooth/gm)];
  assert.deepEqual(
    smooth.map((match) => match[1].trim()),
    ["html:where([data-smooth-scroll])"],
  );
});
