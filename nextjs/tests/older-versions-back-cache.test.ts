/**
 * #2993: a client-side Back to /older-versions remounts the page. Its list
 * used to start empty on every mount, so the browser restored the scroll
 * position against the short loading skeleton and landed thousands of pixels
 * too high. The parsed feed is now kept for the tab, so a second mount renders
 * the full list, with no skeleton, on its FIRST render.
 *
 * HOW. The REAL page renders through `renderToStaticMarkup`, which runs no
 * effect, so `react` is mocked with the real module plus a `useEffect` that
 * records the page's effects; the test then runs the fetch effect by hand, with
 * a stub `fetch` and a stub `DOMParser` that reads the few tags the page asks
 * for. A second render is the second mount: only module state survives.
 *
 * WHAT IT DOES NOT PROVE: where the browser lands. The PR's browser
 * measurement does that.
 */
import assert from "node:assert/strict";
import { createRequire } from "node:module";
import test from "node:test";

import { moduleMock } from "./module-mock";

const require = createRequire(import.meta.url);
const realReact = require("react") as typeof import("react");

type Effect = () => void | (() => void);

let effects: Effect[] = [];

moduleMock.module("react", {
  defaultExport: realReact,
  namedExports: {
    ...realReact,
    useEffect: (effect: Effect) => {
      effects.push(effect);
    },
  },
});
moduleMock.module("next-intl", {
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
let fetches = 0;

Object.assign(globalThis, {
  DOMParser: StubDOMParser,
  fetch: async () => {
    fetches += 1;

    return new Response(body);
  },
});

const PAGE_PATH = "../app/[locale]/older-versions/page.tsx";

/** One mount: the first render's HTML, then the effects (as after a commit). */
async function mount(): Promise<string> {
  const { createElement } = await import("react");
  const { renderToStaticMarkup } = await import("react-dom/server");
  const { default: Page } = (await import(PAGE_PATH)) as {
    default: () => null;
  };

  effects = [];
  const html = renderToStaticMarkup(createElement(Page));

  assert.ok(effects.length > 0, "the useEffect mock never bound");
  // The reveal hook's effect needs a requestAnimationFrame; only the page's
  // own effect fetches, and it is the last one the page registers.
  effects.at(-1)?.();
  await new Promise((resolve) => setTimeout(resolve, 10));

  return html;
}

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

test("the second mount renders the whole list first, with no skeleton and no fetch", async () => {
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
  assert.equal(fetches, 1, "the kept list needs no second request");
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
