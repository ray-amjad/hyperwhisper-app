/**
 * #2850: the provider button pins its row, but said so by colour only. It now
 * carries `aria-pressed`, like the other toggles of the matrix.
 * #3053: a region header partly under the sticky Provider column stayed there
 * when it took keyboard focus. The header now scrolls itself clear.
 *
 * Renders the REAL component. The pinned state needs a click, so `react` is
 * mocked with the real module plus a `useState` that forces the component's
 * sixth call (`pinnedVendor`), and throws if that slot does not start null.
 *
 * WHAT IT DOES NOT PROVE: that the header ends up clear of the column. The
 * PR's browser measurement does that.
 */
import assert from "node:assert/strict";
import { createRequire } from "node:module";
import test from "node:test";

import {
  DURATION_BUCKETS,
  type LatencyMatrixData,
} from "@/lib/latency/types";

import { moduleMock } from "./module-mock";

const require = createRequire(import.meta.url);
const realReact = require("react") as typeof import("react");
const realUseState = realReact.useState;
const PINNED_VENDOR_CALL = 6;

let pinnedVendor: string | null = null;
let stateCalls = 0;

moduleMock.module("react", {
  defaultExport: realReact,
  namedExports: {
    ...realReact,
    useState: (initial: unknown) => {
      stateCalls += 1;
      if (stateCalls !== PINNED_VENDOR_CALL) return realUseState(initial);
      assert.equal(initial, null, "pinnedVendor is not the sixth useState");

      return [pinnedVendor, () => {}];
    },
  },
});

const DATA = {
  regions: ["iad"],
  totalSamples: 2000,
  windowDays: 7,
  vendors: ["Groq", "Deepgram"].map((label) => ({
    vendor: label.toLowerCase(),
    label,
    cells: [
      { region: "iad", samples: 1000, p50: 300, p95: 600, p99: 900, errorRate: 0 },
    ],
    models: [],
  })),
} as unknown as LatencyMatrixData;

const MATRIX_PATH = "../components/latency/LatencyMatrix.tsx";

/** `[provider, aria-pressed]` of every pin button. */
async function pins(pinned: string | null) {
  const { createElement } = await import("react");
  const { renderToStaticMarkup } = await import("react-dom/server");
  const { default: LatencyMatrix } = (await import(MATRIX_PATH)) as {
    default: (props: Record<string, unknown>) => null;
  };

  pinnedVendor = pinned;
  stateCalls = 0;
  const html = renderToStaticMarkup(
    createElement(LatencyMatrix, {
      matrices: Object.fromEntries(DURATION_BUCKETS.map((b) => [b, DATA])),
      defaultBucket: DURATION_BUCKETS[0],
    }),
  );

  return Array.from(
    html.matchAll(/<button\b([^>]*title="Pin this provider"[^>]*)>(.*?)<\/button>/g),
  ).map(([, attributes, inner]) => [
    inner.replace(/<[^>]*>/g, ""),
    /aria-pressed="([^"]*)"/.exec(attributes)?.[1] ?? null,
  ]);
}

test("with nothing pinned every provider button is not pressed", async () => {
  assert.deepEqual(Object.fromEntries(await pins(null)), {
    Groq: "false",
    Deepgram: "false",
  });
});

test("only the pinned provider's button is pressed", async () => {
  assert.deepEqual(Object.fromEntries(await pins("groq")), {
    Groq: "true",
    Deepgram: "false",
  });
});

test("a header scrolls clear on keyboard focus, and never under a mouse press", async () => {
  const { scrollHeaderClear } = (await import(MATRIX_PATH)) as {
    scrollHeaderClear?: (event: object) => void;
  };

  assert.ok(scrollHeaderClear, "no scrollHeaderClear export");
  const calls: unknown[] = [];
  const focus = (focusVisible: boolean) =>
    scrollHeaderClear({
      currentTarget: {
        matches: (selector: string) =>
          selector === ":focus-visible" && focusVisible,
        scrollIntoView: (options: unknown) => calls.push(options),
      },
    });

  focus(false);
  assert.deepEqual(calls, []);
  focus(true);
  assert.deepEqual(calls, [{ block: "nearest", inline: "nearest" }]);
});
