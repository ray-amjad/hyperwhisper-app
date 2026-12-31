import assert from "node:assert/strict";
import { test } from "node:test";

import {
  applySeoYear,
  applySeoYearToHtml,
  applySeoYearToText,
  seoYear,
} from "../src/content/seo-year";

test("seoYear is the UTC calendar year", () => {
  assert.equal(seoYear(new Date("2026-12-31T23:00:00.000Z")), 2026);
  assert.equal(seoYear(new Date("2027-01-01T00:00:00.000Z")), 2027);
});

test("title and description stamps roll to the supplied year", () => {
  assert.equal(applySeoYearToText("Best X (2026)", 2027), "Best X (2027)");
  assert.equal(
    applySeoYearToText("Which App Is Better in 2026?", 2027),
    "Which App Is Better in 2027?",
  );
  assert.equal(
    applySeoYearToText("A Practical Guide for 2026", 2027),
    "A Practical Guide for 2027",
  );
  assert.equal(
    applySeoYearToText("Best AI Apps for iPhone ({{YEAR}}): ChatGPT, Claude", 2027),
    "Best AI Apps for iPhone (2027): ChatGPT, Claude",
  );
});

test("HTML only replaces the token, not dated facts", () => {
  assert.equal(
    applySeoYearToHtml(
      "<p>Updated February 14, 2026. Best in {{YEAR}}.</p>",
      2027,
    ),
    "<p>Updated February 14, 2026. Best in 2027.</p>",
  );
});

test("applySeoYear does not mutate the source post", () => {
  const post = {
    frontMatter: {
      title: "Best X ({{YEAR}})",
      description: "Guide for 2026.",
    },
    html: "<p>Updated December 9, 2026. In {{YEAR}}.</p>",
  };
  const next = applySeoYear(post, 2027);
  assert.equal(next.frontMatter.title, "Best X (2027)");
  assert.equal(next.frontMatter.description, "Guide for 2027.");
  assert.equal(next.html, "<p>Updated December 9, 2026. In 2027.</p>");
  assert.equal(post.frontMatter.title, "Best X ({{YEAR}})");
  assert.equal(post.frontMatter.description, "Guide for 2026.");
  assert.equal(post.html, "<p>Updated December 9, 2026. In {{YEAR}}.</p>");
});
