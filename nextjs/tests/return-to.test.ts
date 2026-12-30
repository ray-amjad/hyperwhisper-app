import assert from "node:assert/strict";
import test from "node:test";

import { sanitizeReturnTo } from "../src/lib/return-to";

const FALLBACK = "/en/user/dashboard";
const sanitize = (url: string | undefined) => sanitizeReturnTo(url, FALLBACK);

test("accepts relative callback paths that start with a single slash", () => {
  assert.equal(
    sanitize("/en/user/dashboard"),
    "/en/user/dashboard",
  );
  assert.equal(
    sanitize("/en/user/dashboard?tab=credits"),
    "/en/user/dashboard?tab=credits",
  );
  assert.equal(sanitize("/"), "/");
});

test("falls back when callbackURL is missing or empty", () => {
  assert.equal(
    sanitize(undefined),
    FALLBACK,
  );
  assert.equal(sanitize(""), FALLBACK);
});

test("rejects off-origin redirect targets", () => {
  assert.equal(
    sanitize("https://evil.example"),
    FALLBACK,
  );
  assert.equal(
    sanitize("http://evil.example"),
    FALLBACK,
  );
  assert.equal(
    sanitize("//evil.example/path"),
    FALLBACK,
  );
  assert.equal(
    sanitize("/\\evil.example/path"),
    FALLBACK,
  );
  assert.equal(
    sanitize("dashboard"),
    FALLBACK,
  );
});

test("sanitizeReturnTo honors a caller-supplied fallback", () => {
  const fallback = "/fr/user/dashboard";
  assert.equal(sanitizeReturnTo("/fr/user/customers", fallback), "/fr/user/customers");
  assert.equal(sanitizeReturnTo(null, fallback), fallback);
  assert.equal(sanitizeReturnTo(undefined, fallback), fallback);
  assert.equal(sanitizeReturnTo("", fallback), fallback);
});

test("sanitizeReturnTo blocks protocol-relative and backslash open redirects", () => {
  const fallback = "/en/user/dashboard";
  assert.equal(sanitizeReturnTo("//evil.com", fallback), fallback);
  assert.equal(sanitizeReturnTo("/\\evil.com", fallback), fallback);
  assert.equal(sanitizeReturnTo("https://evil.com", fallback), fallback);
});

test("sanitizeReturnTo blocks tab/CR/LF smuggled past the prefix checks", () => {
  const fallback = "/en/user/dashboard";
  assert.equal(sanitizeReturnTo("/\t/evil.com", fallback), fallback);
  assert.equal(sanitizeReturnTo("/\n/evil.com", fallback), fallback);
  assert.equal(sanitizeReturnTo("/\r/evil.com", fallback), fallback);
  assert.equal(sanitizeReturnTo("/\t\t//evil.com", fallback), fallback);
  assert.equal(sanitizeReturnTo("/\t\\evil.com", fallback), fallback);
  assert.equal(sanitizeReturnTo("/\r\n/evil.com", fallback), fallback);
  assert.equal(sanitize("/\t/evil.com"), FALLBACK);
});

test("every sanitized target resolves to the same origin", () => {
  const origin = "https://hyperwhisper.com";
  const hostile = [
    "/\t/evil.com",
    "/\n/evil.com",
    "/\r/evil.com",
    "/\t\t//evil.com",
    "/\t\\evil.com",
    "//evil.com",
    "/\\evil.com",
    "https://evil.com",
  ];

  for (const target of hostile) {
    const resolved = new URL(sanitize(target), origin);
    assert.equal(resolved.origin, origin, `${JSON.stringify(target)} escaped the origin`);
  }
});

test("sanitizeReturnTo still accepts ordinary paths with query and hash", () => {
  const fallback = "/en/user/dashboard";
  assert.equal(
    sanitizeReturnTo("/en/user/dashboard?tab=credits#usage", fallback),
    "/en/user/dashboard?tab=credits#usage",
  );
});
