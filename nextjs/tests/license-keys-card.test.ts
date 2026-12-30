/**
 * The dashboard Account Keys card, and the panel that shows a new key once
 * (#2012), with its copy button when the Clipboard API refuses (#872:
 * insecure context, denied permission, unfocused document).
 *
 * HOW, with no DOM and no click. This repo has no jsdom and no testing-library,
 * and `renderToStaticMarkup` never runs an event handler. So this file calls the
 * component as a plain function under a tiny `useState` dispatcher installed on
 * React's own internals (`H`, the slot every hook reads its dispatcher from),
 * pulls the REAL `onClick` off the copy button in the element tree it returns,
 * invokes it, and then calls the card again to read the state that click left
 * behind. The tree is serialised with the real `renderToStaticMarkup`, which
 * swaps its own dispatcher in and restores ours after.
 *
 * WHAT IT DOES NOT PROVE: a committed client re-render in a browser, or that a
 * screen reader announces the status region.
 */
import assert from "node:assert/strict";
import test, { afterEach, beforeEach } from "node:test";
import * as React from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { createTranslator } from "use-intl";

import en from "../messages/en.json";

import { moduleMock, moduleUrl } from "./module-mock";

// A variable specifier: a literal `.tsx` specifier is TS5097 under this
// tsconfig (the same rule the other component tests here document).
const CARD_PATH = "../components/customer/dashboard/LicenseKeysCard.tsx";

const PANEL_PATH = "../components/customer/dashboard/NewAccountKeyPanel.tsx";

const text = en.licenseKeysCard;
const allMessages = en as unknown as Record<string, Record<string, string>>;
const FAILURE = "Couldn&#x27;t copy it.";

moduleMock.module("use-intl", {
  namedExports: {
    useLocale: () => "en",
    useTranslations: (namespace: string) =>
      createTranslator({ locale: "en", messages: allMessages, namespace }),
  },
});

// Built from parts so no credential-shaped literal sits in the source.
const SAMPLE = ["AAAA", "BBBB", "CCCC", "DDDD"].join("-");

interface Internals {
  H: unknown;
}

const internals = (
  React as unknown as {
    __CLIENT_INTERNALS_DO_NOT_USE_OR_WARN_USERS_THEY_CANNOT_UPGRADE: Internals;
  }
).__CLIENT_INTERNALS_DO_NOT_USE_OR_WARN_USERS_THEY_CANNOT_UPGRADE;

/** One mounted card's hook state, kept across calls in call order. */
let slots: unknown[] = [];
let cursor = 0;

const dispatcher = {
  useState<S>(initial: S | (() => S)) {
    const index = cursor++;

    if (slots.length <= index) {
      slots.push(typeof initial === "function" ? (initial as () => S)() : initial);
    }

    const set = (next: S | ((prev: S) => S)) => {
      slots[index] =
        typeof next === "function" ? (next as (prev: S) => S)(slots[index] as S) : next;
    };

    return [slots[index] as S, set];
  },
  useRef<T>(initial: T) {
    const index = cursor++;

    if (slots.length <= index) slots.push({ current: initial });

    return slots[index] as { current: T };
  },
  // Effects never run here: the card is called as a plain function, not mounted.
  useEffect() {},
};

interface Element {
  type: unknown;
  props: { children?: unknown; title?: string; onClick?: () => unknown };
}

type Card = (props: {
  licenses: { id: string; key: string; status: string }[];
  hiddenNote?: string;
  newKeys?: React.ReactNode;
}) => Element;

/** Calls the real card under the shim and returns its element tree. */
async function renderCard(
  props: Parameters<Card>[0] = {
    licenses: [{ id: "l1", key: "HW-AAAA…", status: "granted" }],
  },
): Promise<Element> {
  const { default: LicenseKeysCard } = (await import(CARD_PATH)) as {
    default: Card;
  };

  cursor = 0;
  internals.H = dispatcher;

  try {
    return LicenseKeysCard(props);
  } finally {
    internals.H = null;
  }
}

let dismissed = 0;

/** Calls the real new-key panel under the shim. */
async function renderPanel(): Promise<Element> {
  const { default: Panel } = (await import(PANEL_PATH)) as {
    default: (props: { accountKey: string; onDone: () => void }) => Element;
  };

  cursor = 0;
  internals.H = dispatcher;

  try {
    return Panel({ accountKey: SAMPLE, onDone: () => (dismissed += 1) });
  } finally {
    internals.H = null;
  }
}

const panelMarkup = async () =>
  renderToStaticMarkup((await renderPanel()) as unknown as React.ReactElement);

/** Clicks the copy button and lets the handler's promise settle. */
async function clickCopy(): Promise<unknown> {
  const [button] = findAll(await renderPanel(), isButton);

  assert.ok(button?.props.onClick, "the panel rendered no copy button");

  const returned = button.props.onClick();

  await new Promise((resolve) => setImmediate(resolve));

  return returned;
}

const rejections: unknown[] = [];
const onRejection = (reason: unknown) => rejections.push(reason);
const originalNavigator = Object.getOwnPropertyDescriptor(globalThis, "navigator");

function stubWriteText(writeText: (text: string) => Promise<void>) {
  Object.defineProperty(globalThis, "navigator", {
    configurable: true,
    value: { clipboard: { writeText } },
  });
}

beforeEach(() => {
  slots = [];
  dismissed = 0;
  rejections.length = 0;
  process.on("unhandledRejection", onRejection);
});

afterEach(() => {
  process.off("unhandledRejection", onRejection);

  if (originalNavigator) {
    Object.defineProperty(globalThis, "navigator", originalNavigator);
  }
});

test("the new-key panel shows the whole key, and goes when the user says it is saved", async () => {
  const tree = await renderPanel();
  const html = await panelMarkup();

  assert.ok(html.includes(SAMPLE));
  assert.ok(html.includes(text.newKeyBody));
  const [code] = findAll(tree, isCode);

  // The whole key stays readable on a phone, and one tap selects it.
  assert.match(classOf(code), /\bbreak-all\b/);
  assert.match(classOf(code), /\bselect-all\b/);
  assert.equal((code.props as { dir?: string }).dir, "ltr");

  const [, done] = findAll(tree, isButton);

  assert.equal(textOf(done), text.newKeyDone);
  done.props.onClick?.();
  assert.equal(dismissed, 1);
});

test("a refused copy settles quietly and shows the failure message", async () => {
  const written: string[] = [];

  stubWriteText(async (value) => {
    written.push(value);
    throw new DOMException("Document is not focused.", "NotAllowedError");
  });

  // The button's handler returns nothing: the promise is consumed, not handed
  // to React, so a rejection inside it cannot escape the click.
  assert.equal(await clickCopy(), undefined);
  assert.deepEqual(written, [SAMPLE]);
  assert.deepEqual(rejections, []);

  const html = await panelMarkup();

  assert.match(html, /role="status"/);
  assert.ok(html.includes(FAILURE), "the failure message was not rendered");
  assert.ok(html.includes(SAMPLE), "the key must stay on screen to copy by hand");
  assert.equal(textOf(findAll(await renderPanel(), isButton)[0]), text.newKeyCopy);
  // Copying does not count as saved: only the user's own click closes it.
  assert.equal(dismissed, 0);
});

test("each copy shows its own result only", async () => {
  const button = async () => textOf(findAll(await renderPanel(), isButton)[0]);

  stubWriteText(async () => {});
  await clickCopy();
  assert.equal(await button(), text.newKeyCopied);
  assert.ok(!(await panelMarkup()).includes(FAILURE));

  stubWriteText(async () => {
    throw new Error("denied");
  });
  await clickCopy();
  assert.equal(await button(), text.newKeyCopy);
  assert.ok((await panelMarkup()).includes(FAILURE));

  stubWriteText(async () => {});
  await clickCopy();
  assert.equal(await button(), text.newKeyCopied);
  assert.ok(!(await panelMarkup()).includes(FAILURE));
  assert.deepEqual(rejections, []);
});

/** Depth-first search of the element tree for every node `match` accepts. */
function findAll(node: unknown, match: (element: Element) => boolean): Element[] {
  if (Array.isArray(node)) return node.flatMap((child) => findAll(child, match));

  if (!node || typeof node !== "object" || !("props" in node)) return [];

  const element = node as Element;
  const below = findAll(element.props.children, match);

  return match(element) ? [element, ...below] : below;
}

const classOf = (element: Element) =>
  String((element.props as { className?: string }).className ?? "");
const isCode = (element: Element) => element.type === "code";
// #1664: inactive keys sat between active ones, a 320px phone pushed the page
// sideways or cut every key to a shared "HW-C…" prefix, and Credit Purchases
// listed every grant.
test("active keys come first, each group in the order the server sent", async () => {
  const html = await renderMarkup([
    { id: "a", key: "HW-AAAA…", status: "granted" },
    { id: "b", key: "HW-BBBB…", status: "revoked" },
    { id: "c", key: "HW-CCCC…", status: "granted" },
    { id: "d", key: "HW-DDDD…", status: "refunded" },
    { id: "e", key: "HW-EEEE…", status: "granted" },
  ]);

  const order = Array.from(html.matchAll(/HW-([A-Z]{4})…/g)).map((m) => m[1]);
  assert.deepEqual(order, ["AAAA", "CCCC", "EEEE", "BBBB", "DDDD"]);

  const badges = Array.from(html.matchAll(/>(Active|Inactive)</g)).map((m) => m[1]);
  assert.deepEqual(badges, ["Active", "Active", "Active", "Inactive", "Inactive"]);
});

test("the key's row wraps on a narrow screen", async () => {
  const tree = await renderCard();
  const rows = findAll(
    tree,
    (element) => /\bflex\b/.test(classOf(element)) && findAll(element.props.children, isCode).length > 0,
  );

  // One row: the key and its badge.
  assert.equal(rows.length, 1);
  for (const row of rows) assert.match(classOf(row), /\bflex-wrap\b/);
});

/** A plain render: the shim is not installed, so React's own dispatcher runs. */
async function renderMarkup(licenses: { id: string; key: string; status: string }[]) {
  const { default: Card } = (await import(CARD_PATH)) as {
    default: React.ComponentType<{ licenses: typeof licenses }>;
  };

  return renderToStaticMarkup(React.createElement(Card, { licenses }));
}

// ---- Credit Purchases (CreditHistoryCard) ----

const HISTORY_PATH = "../components/customer/dashboard/CreditHistoryCard.tsx";

interface Grant {
  id: string;
  createdAt: string;
  expiresAt: string | null;
  originalAmount: number;
  remainingAmount: number;
  expired: boolean;
  status: string;
}

let history: { grants: Grant[] } = { grants: [] };

import {mockScreenQueries} from "./screen-queries";
mockScreenQueries({
"customer.creditHistory": () => ({ data: history, isLoading: false, error: null })
});

/** Newest-first, as the server sends it; every third grant is expired. */
function grants(count: number): Grant[] {
  return Array.from({ length: count }, (_, i) => ({
    id: `g${i + 1}`,
    createdAt: new Date(Date.UTC(2026, 9, 28 - i)).toISOString(),
    expiresAt: new Date(Date.UTC(2027, 0, 1)).toISOString(),
    // Distinct, so the markup says which grant is which.
    originalAmount: (i + 1) * 1000 + 7,
    remainingAmount: 1,
    expired: (i + 1) % 3 === 0,
    status: "active",
  }));
}

/** Calls the real card under the shim and returns its element tree. */
async function renderHistory(): Promise<Element> {
  const { default: CreditHistoryCard } = (await import(HISTORY_PATH)) as {
    default: (props: { gap?: string }) => Element;
  };

  cursor = 0;
  internals.H = dispatcher;

  try {
    return CreditHistoryCard({});
  } finally {
    internals.H = null;
  }
}

const isButton = (element: Element) => element.type === "button";
const textOf = (node: unknown): string =>
  Array.isArray(node)
    ? node.map(textOf).join("")
    : typeof node === "string" || typeof node === "number"
      ? String(node)
      : node && typeof node === "object" && "props" in node
        ? textOf((node as Element).props.children)
        : "";

/** The grants on screen, by their distinct amount, in screen order. */
function shownAmounts(tree: Element): number[] {
  const html = renderToStaticMarkup(tree as unknown as React.ReactElement);
  return Array.from(html.matchAll(/<bdi>([\d,]+) credits<\/bdi>/g)).map((m) =>
    Number(m[1].replace(/,/g, "")),
  );
}

test("Credit Purchases shows the 5 newest live grants and a Show all button", async () => {
  history = { grants: grants(24) };

  const tree = await renderHistory();
  // g3, g6 are expired: the first five live ones are g1, g2, g4, g5, g7.
  assert.deepEqual(shownAmounts(tree), [1007, 2007, 4007, 5007, 7007]);

  const [button] = findAll(tree, isButton);
  assert.ok(button, "no Show all button");
  assert.equal(textOf(button.props.children), "Show all 24");
  assert.equal((button.props as { "aria-expanded"?: boolean })["aria-expanded"], false);
});

test("Show all lists every grant, expired ones last, and Show fewer folds it", async () => {
  history = { grants: grants(24) };

  const [button] = findAll(await renderHistory(), isButton);
  button.props.onClick?.();

  const open = await renderHistory();
  const amounts = shownAmounts(open);
  const live = grants(24).filter((g) => !g.expired).map((g) => g.originalAmount);
  const expired = grants(24).filter((g) => g.expired).map((g) => g.originalAmount);
  assert.deepEqual(amounts, [...live, ...expired]);

  const [fold] = findAll(open, isButton);
  assert.equal(textOf(fold.props.children), "Show fewer");
  assert.equal((fold.props as { "aria-expanded"?: boolean })["aria-expanded"], true);

  fold.props.onClick?.();
  assert.equal(shownAmounts(await renderHistory()).length, 5);
});

test("5 or fewer grants show in full with no button", async () => {
  for (const count of [1, 5]) {
    slots = [];
    history = { grants: grants(count) };
    const tree = await renderHistory();
    assert.equal(shownAmounts(tree).length, count);
    assert.deepEqual(findAll(tree, isButton), []);
  }
});

test("6 grants fold to 5 behind Show all 6", async () => {
  history = { grants: grants(6) };
  const tree = await renderHistory();
  assert.equal(shownAmounts(tree).length, 5);
  assert.equal(textOf(findAll(tree, isButton)[0].props.children), "Show all 6");
});

test("the list has no way to show or copy a key, and says why once", async () => {
  const hiddenNote = "Only the start of each key is shown.";
  const row = { id: "l1", key: "HW-AAAA…", status: "granted" };
  const card = await renderCard({ licenses: [row, { ...row, id: "l2" }], hiddenNote });

  assert.deepEqual(findAll(card, isButton), []);
  const html = renderToStaticMarkup(card as unknown as React.ReactElement);
  assert.equal(html.split("HW-AAAA…").length - 1, 2);
  assert.equal(html.split(hiddenNote).length - 1, 1);
});

test("new keys sit above the list", async () => {
  const html = renderToStaticMarkup(
    (await renderCard({
      licenses: [{ id: "l1", key: "HW-AAAA…", status: "granted" }],
      newKeys: "NEW KEYS",
    })) as unknown as React.ReactElement,
  );

  assert.ok(html.indexOf("NEW KEYS") >= 0 && html.indexOf("NEW KEYS") < html.indexOf("HW-AAAA…"));
});
