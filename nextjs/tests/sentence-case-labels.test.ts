/**
 * #1078, #1101: the site writes its action labels and section headings in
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
      en.support.getInTouch,
    ],
    [
      "Download now",
      "Download again",
      "Contact sales",
      "Default email client",
      "Get in touch",
    ],
  );
});

test("the hard-coded labels are sentence case", () => {
  const signIn = read("app/[locale]/user/sign-in/SignInClient.tsx");

  assert.doesNotMatch(signIn, /"Sign In"|Back to Home/);
  assert.equal(signIn.match(/^\s+Back to home$/gm)?.length, 2);
  assert.match(
    read("components/landing/EnterpriseContactModal.tsx"),
    /<h3[^>]*>Contact sales<\/h3>/,
  );
});
