/**
 * SEO year stamps in titles, descriptions, and (for code posts) HTML.
 *
 * Titles such as "Best Dictation App (2026)" go stale on 1 January. Code posts
 * write `{{YEAR}}`; applySeoYear fills it at render so a Worker isolate that
 * spans New Year still serves the current UTC year. Stored Outrank titles often
 * hard-code 20xx. Listing cards, <title>, and the H1 (PageHero) read
 * frontMatter, so those strings are freshened too. Article HTML is not
 * rewritten except for the token, so dated facts stay put.
 */

export const SEO_YEAR_TOKEN = "{{YEAR}}";

/** Calendar year in UTC, so 31 Dec evening in the US still matches the crawl day. */
export function seoYear(now = new Date()): number {
  return now.getUTCFullYear();
}

/** 2020–2039, the window Outrank and code-post titles use as “current year”. */
const TITLE_YEAR = /\b20[2-3]\d\b/g;

function replaceToken(text: string, year: string): string {
  return text.replaceAll(SEO_YEAR_TOKEN, year);
}

/** Titles and meta descriptions: token plus leftover 20xx SEO stamps. */
export function applySeoYearToText(text: string, year = seoYear()): string {
  return replaceToken(text, String(year)).replace(TITLE_YEAR, String(year));
}

/** HTML bodies: token only. Month+day dates must not roll over. */
export function applySeoYearToHtml(html: string, year = seoYear()): string {
  return replaceToken(html, String(year));
}

export function applySeoYear<
  T extends {
    frontMatter: { title: string; description: string };
    html?: string;
  },
>(post: T, year = seoYear()): T {
  return {
    ...post,
    frontMatter: {
      ...post.frontMatter,
      title: applySeoYearToText(post.frontMatter.title, year),
      description: applySeoYearToText(post.frontMatter.description, year),
    },
    ...(typeof post.html === "string"
      ? { html: applySeoYearToHtml(post.html, year) }
      : {}),
  };
}
