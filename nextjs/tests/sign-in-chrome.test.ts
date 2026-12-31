import assert from "node:assert/strict";
import test from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";

import { MagicLinkSentIcon, SignInBackdrop, SignInHeader } from "../app/routes/portal/SignInChrome";
import { SKIES } from "../components/landing/DuskPage";

test("the sign-in artwork and heading render independently of the sign-in form", () => {
  const backdrop = renderToStaticMarkup(createElement(SignInBackdrop));
  const header = renderToStaticMarkup(createElement(SignInHeader));
  const icon = renderToStaticMarkup(createElement(MagicLinkSentIcon));

  assert.ok(backdrop.includes(SKIES.dusk.srcSet));
  assert.equal(backdrop.match(/aria-hidden="true"/g)?.length, 2);
  assert.match(header, /<h1[^>]*>HyperWhisper<\/h1>/);
  assert.match(icon, /<svg class="t-success-check /);
  assert.match(icon, /<path [^>]*pathLength="1"/);
});
