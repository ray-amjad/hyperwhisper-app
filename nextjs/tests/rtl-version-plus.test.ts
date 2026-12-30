/**
 * #2836: on /ar/download and /he/download the Linux sentence read
 * "+Ubuntu 22.04" and "+Debian 12". A "+" is a neutral character: between a
 * Latin version and Arabic or Hebrew text (or the end of the line) it takes
 * the paragraph's direction and lands on the wrong side. A left-to-right mark
 * (U+200E) after it keeps it with its number.
 *
 * Reads every string of the two RTL catalogues: after the "+" of an OS
 * version, the next letter must be Latin or the mark.
 */
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

/** Rendered as one line, "macOS 14.6+, Windows 10+, Linux (amd64)". */
const FOLLOWED_BY_LATIN = new Set(["hero.macos", "hero.windows"]);

function strings(node: unknown, path = ""): [string, string][] {
  if (typeof node === "string") return [[path, node]];
  if (node === null || typeof node !== "object") return [];

  return Object.entries(node).flatMap(([key, value]) =>
    strings(value, path ? `${path}.${key}` : key),
  );
}

function strayPluses(value: string): string[] {
  return Array.from(
    value.matchAll(/(?:macOS|Windows|Ubuntu|Debian) [\d.]+\+/g),
  )
    .filter((m) => {
      const next = value
        .slice((m.index ?? 0) + m[0].length)
        .match(/[\u200eA-Za-z\u0590-\u08ff]/)?.[0];

      return next === undefined || !/[\u200eA-Za-z]/.test(next);
    })
    .map((m) => m[0]);
}

test("the check flags a + followed by RTL text or by nothing", () => {
  assert.deepEqual(strayPluses("Ubuntu 22.04+ وDebian 12+"), [
    "Ubuntu 22.04+",
    "Debian 12+",
  ]);
  assert.deepEqual(strayPluses("Ubuntu 22.04+ · Debian 12+ · amd64"), []);
});

for (const locale of ["ar", "he"]) {
  test(`${locale}: every OS version keeps its + after the number`, () => {
    const messages: unknown = JSON.parse(
      readFileSync(new URL(`../messages/${locale}.json`, import.meta.url), "utf8"),
    );
    const all = strings(messages);

    assert.ok(all.some(([path]) => path === "downloadPage.linuxTargets"));
    assert.deepEqual(
      all
        .filter(([path]) => !FOLLOWED_BY_LATIN.has(path))
        .flatMap(([path, value]) =>
          strayPluses(value).map((plus) => `${path}: ${plus}`),
        ),
      [],
    );
  });
}
