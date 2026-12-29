/**
 * #760: a failed sign-in on `/[locale]/user/sign-in` is announced to a screen
 * reader, and the field at fault says so.
 *
 * `app/routes/portal/SignInClient.tsx` used to paint the
 * failure into a plain `<div>`: no `role="alert"`, no `aria-invalid` on the
 * field, nothing joining the two. A screen reader user pressed the button and
 * heard nothing. This file renders the REAL component
 * in its failed state and reads those attributes off the served markup.
 *
 * HOW, with no DOM and no click. The render-phase update rule that
 * `tests/cloud-credits-card-error-state.test.ts` documents: a `useState` setter
 * called synchronously DURING the component's own render is applied inside one
 * `renderToStaticMarkup`. `react/jsx-runtime` is wrapped (delegating to the
 * real one) so that, when the component builds a `<form>`, that form's own
 * `onSubmit` is called. The submit handler is `async`, but it runs
 * synchronously up to its first `await`; `authClient.signIn.magicLink` is
 * stubbed to THROW synchronously, so the handler's own `catch` calls the real
 * `setEmailError` inside that same render.
 *
 * WHAT IT DOES NOT PROVE. Production sets the error after an awaited network
 * answer, from a real submit event, and the repaint is a client commit. That
 * path is not driven here. Nor is the error inside the `magicLinkSent` branch
 * (it is only reachable after an awaited send succeeds); that branch renders
 * the same `emailErrorBanner` variable, and has no `#email` input to mark.
 * `older-versions/page.tsx` is not covered either: its error comes from a
 * fetch in `useEffect`, which a server render never runs.
 */
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test, { beforeEach } from "node:test";
import { IntlProvider } from "use-intl";
import { createElement, type ReactElement } from "react";
import * as realJsxRuntime from "react/jsx-runtime";
import { renderToStaticMarkup } from "react-dom/server";

import { moduleMock, moduleUrl } from "./module-mock";

const enMessages = JSON.parse(
  readFileSync(new URL("../messages/en.json", import.meta.url), "utf8"),
) as Record<string, unknown>;

/** Whether the next render submits the form. */
let submitting = false;
/** Set once fired in this render, so the settle re-render is inert. */
let submitted = false;
/** The page's query string for the next render (#2070 reads `?error=`). */
let searchParams = new URLSearchParams();

function fireSubmit(type: unknown, props: unknown): void {
  if (!submitting || submitted || type !== "form") return;
  submitted = true;
  (props as { onSubmit?: () => void }).onSubmit?.();
}

type JsxFn = (type: unknown, props: unknown, key?: unknown) => unknown;
const realJsx = realJsxRuntime.jsx as unknown as JsxFn;
const realJsxs = realJsxRuntime.jsxs as unknown as JsxFn;

moduleMock.module("react/jsx-runtime", {
  namedExports: {
    Fragment: realJsxRuntime.Fragment,
    jsx: (type: unknown, props: unknown, key?: unknown) => {
      fireSubmit(type, props);

      return realJsx(type, props, key);
    },
    jsxs: (type: unknown, props: unknown, key?: unknown) => {
      fireSubmit(type, props);

      return realJsxs(type, props, key);
    },
  },
});

import {createRequire} from "node:module";
import {pathToFileURL} from "node:url";
moduleMock.module(pathToFileURL(createRequire(import.meta.url).resolve("react-router")).href, {
  namedExports: {
    useNavigate: () => () => {},
    useSearchParams: () => [searchParams],
    useParams: () => ({ locale: "en" }),
  },
});

/**
 * Also keeps Better Auth's client out of the graph: it reaches for `window`
 * and `BETTER_AUTH_URL` at import time. `magicLink` throws synchronously so the
 * send handler's `catch` runs inside the render.
 */
moduleMock.module(moduleUrl("../src/lib/auth-client.ts"), {
  namedExports: {
    authClient: {
      signIn: {
        magicLink: () => {
          throw new Error("offline");
        },
      },
    },
  },
});

// A VARIABLE specifier, and deferred: a static import would bind before the
// `mock.module` calls above, and a literal `.tsx` specifier is a TS5097 error.
const COMPONENT_PATH = "../app/routes/portal/SignInClient.tsx";

const UNEXPECTED = "An unexpected error occurred. Please try again.";

async function render(next: boolean): Promise<string> {
  submitting = next;
  const { default: SignInClient } = (await import(COMPONENT_PATH)) as {
    default: () => ReactElement;
  };

  // #2070: the component reads its one translated string through next-intl,
  // so it renders inside the provider `app/[locale]/layout.tsx` gives it.
  return renderToStaticMarkup(
    createElement(
      IntlProvider,
      {
        locale: "en",
        messages: enMessages,
        timeZone: "UTC",
        children: createElement(SignInClient),
      },
    ),
  );
}

/** The opening tag of the element with this id. */
function tagWithId(html: string, id: string): string {
  const match = new RegExp(`<[a-z]+ [^>]*id="${id}"[^>]*>`).exec(html);

  assert.ok(match, `no element with id="${id}" in the markup`);

  return match[0];
}

beforeEach(() => {
  submitting = false;
  submitted = false;
  searchParams = new URLSearchParams();
});

test("an untouched form marks nothing invalid and announces nothing", async () => {
  const html = await render(false);
  const input = tagWithId(html, "email");

  assert.doesNotMatch(input, /aria-invalid/);
  assert.doesNotMatch(input, /aria-describedby/);
  assert.doesNotMatch(html, /role="alert"/);
  assert.doesNotMatch(html, /id="email-error"/);
});

test("a failed magic-link send is announced as an alert", async () => {
  const html = await render(true);

  assert.ok(html.includes(UNEXPECTED), "the failure never reached the markup");
  assert.match(
    html,
    /<div [^>]*role="alert"[^>]*><p [^>]*id="email-error"[^>]*>An unexpected error/,
  );
});

test("a failed magic-link send marks #email invalid and described", async () => {
  const html = await render(true);
  const input = tagWithId(html, "email");

  assert.match(input, /aria-invalid="true"/);
  assert.match(input, /aria-describedby="email-error"/);
});

test("the page asks for an email and nothing else", async () => {
  const html = await render(false);

  assert.equal(Array.from(html.matchAll(/<input\b/g)).length, 1);
  assert.match(tagWithId(html, "email"), /type="email"/);
  assert.doesNotMatch(html, /Account Key/);
});
