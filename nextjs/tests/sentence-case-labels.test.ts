/**
 * #1078: the site writes its action labels in
 * sentence case. These were the ones in Title Case.
 */
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

const read = (path: string): string =>
  readFileSync(new URL(`../${path}`, import.meta.url), "utf8");

test("the English catalogue's labels are sentence case", () => {
  const en = JSON.parse(read("messages/en.json"));

  assert.deepEqual(
    [
      en.downloadPage.downloadNow,
      en.downloadPage.downloadAgain,
      en.cloudSection.enterprise.cta,
      en.support.defaultClient,
    ],
    [
      "Download now",
      "Download again",
      "Contact sales",
      "Default email client",
    ],
  );
});

test("the hard-coded labels are sentence case", () => {
  const signIn = read("app/[locale]/user/sign-in/SignInClient.tsx");

  assert.doesNotMatch(signIn, /"Sign In"|Back to Home/);
  assert.equal(signIn.match(/^\s+Back to home$/gm)?.length, 2);
});
