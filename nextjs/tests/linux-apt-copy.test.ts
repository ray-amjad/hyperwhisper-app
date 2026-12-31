/**
 * #2094: the Linux tab of /download said "Linux releases also include a static
 * APT repository archive" while `linux-latest.json`, the site's own release
 * record, has `aptArchive: null`. The sentence is gone from every catalogue.
 *
 * The rest of the text starts with HyperWhisper (which runs no public APT
 * endpoint), so in a catalogue that still opens with the claim, "APT" comes
 * before "HyperWhisper".
 */
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

import { locales } from "../src/i18n/locales";

const read = (path: string): unknown =>
  JSON.parse(readFileSync(new URL(`../${path}`, import.meta.url), "utf8"));

test("while the release has no APT archive, no locale says it has one", () => {
  const latest = read("public/linux-latest.json") as {
    aptArchive: string | null;
  };

  // A signed release publishes an archive: then the card can offer it.
  if (latest.aptArchive !== null) return;

  const claiming = locales.filter((locale) => {
    const { aptBody } = (
      read(`messages/${locale}.json`) as { downloadPage: { aptBody: string } }
    ).downloadPage;
    const product = aptBody.indexOf("HyperWhisper");

    return product === -1 || aptBody.indexOf("APT") < product;
  });

  assert.deepEqual(claiming, []);
});
