/**
 * #1657: one credits-per-minute rate for every credits <-> minutes conversion.
 *
 * The admin Customers page used 6.3 credits per minute while the customer
 * dashboard used 1.67, so the admin saw about a quarter of the minutes the
 * customer saw for the same balance. Both pages now read
 * `lib/credits-per-minute.ts`, and the cloud's own `CREDITS_PER_MINUTE` holds
 * the same value.
 *
 * The admin page is a client component the node runner cannot render, so the
 * checks on it read its source: it imports the shared constant, declares no
 * rate of its own, and every minutes figure divides by that constant.
 */
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";

import { CREDITS_PER_MINUTE } from "@/lib/credits-per-minute";

const IMPORT_LINE =
  'import { CREDITS_PER_MINUTE } from "@/lib/credits-per-minute";';

const ADMIN_PAGE =
  "app/routes/portal/authenticated/customers/CustomersClient.tsx";
const DASHBOARD_ROUTER = "src/lib/portal/customer.ts";
const CLOUD_CONSTANTS = "../hyperwhisper-cloud/src/lib/constants.ts";

function source(path: string): string {
  return readFileSync(path, "utf8").replace(/\r\n/g, "\n");
}

test("the portal estimates 5,000 credits at the Scribe v2 base rate", () => {
  assert.equal(CREDITS_PER_MINUTE, 9.83);
  assert.equal(Math.floor(5000 / CREDITS_PER_MINUTE), 508);
});

test("the balance instructions use the same default estimate on every platform", () => {
  const balance = source("src/content/docs/cloud-credits.mdx")
    .split("## See your balance")[1]
    .split("## Buy more credits")[0];
  assert.ok(
    balance.includes(`ElevenLabs Scribe v2 (${CREDITS_PER_MINUTE} credits per minute)`),
  );
  assert.doesNotMatch(balance, /1\.67|one sixth/);
});

test("the old license grant is expressed in hours at today's default rate", () => {
  const grant = source("src/content/docs/going-open-source.mdx")
    .split("\n")
    .find((line) => line.includes("**5,000 HyperWhisper Cloud credits**"));
  assert.ok(grant);
  const hours = (5000 / CREDITS_PER_MINUTE / 60).toFixed(1);
  assert.equal(grant.match(/([\d.]+) hours/)?.[1], hours);
  assert.match(grant, /\/docs\/cloud-credits#/);
});

for (const path of [ADMIN_PAGE, DASHBOARD_ROUTER]) {
  test(`${path} uses the shared rate and declares none of its own`, () => {
    const text = source(path);
    assert.ok(text.includes(IMPORT_LINE), `${path} must import the shared rate`);
    assert.doesNotMatch(text, /\bCREDITS_PER_MINUTE\s*=/);
    assert.doesNotMatch(text, /\b6\.3\b/);
  });
}

test("every minutes figure on the admin page divides by the shared rate", () => {
  const text = source(ADMIN_PAGE);
  // One division, in the helper every figure goes through (#1662).
  assert.equal(text.match(/\/ CREDITS_PER_MINUTE\)/g)?.length, 1);
  const figures = text.match(/\{formatMinutes\(/g) ?? [];
  // Total's "(… min)", the dialog's current balance, and the dialog's
  // "= … minutes of transcription" preview.
  assert.equal(figures.length, 3);
});

test("the cloud's CREDITS_PER_MINUTE equals the portal's", () => {
  const match = source(CLOUD_CONSTANTS).match(
    /export const CREDITS_PER_MINUTE = ([\d.]+);/,
  );
  assert.ok(match, "the cloud constant was not found");
  assert.equal(Number(match[1]), CREDITS_PER_MINUTE);
});
