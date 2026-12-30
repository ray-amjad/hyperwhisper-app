// @ts-check
/**
 * Old Mintlify URLs that moved (docs.json `redirects`). Permanent, so search
 * engines carry the old URL's ranking over. tests/docs-old-urls.test.ts checks
 * every one lands on a page that exists.
 */
/** @type {{ source: string; destination: string; statusCode: 301 }[]} */
export const docsRedirects = [
  { source: "/docs/model-management", destination: "/docs/models", statusCode: 301 },
  // Bare group prefixes Mintlify answered 200 with the group's first page.
  { source: "/docs/api-reference", destination: "/docs/api-reference/local-api/overview", statusCode: 301 },
  { source: "/docs/api-reference/local-api", destination: "/docs/api-reference/local-api/overview", statusCode: 301 },
  { source: "/docs/windows", destination: "/docs/windows/faq", statusCode: 301 },
];

/**
 * `/docs/<slug>.md` -> the Markdown twin route (src/server/http/docs/markdown.ts). Mintlify served
 * these, and agents fetch them. A route cannot end a segment in `.md` next to
 * the page that owns the rest of it, so the twin lives under its own prefix.
 * Dotted paths skip locale detection.
 */
export const docsMarkdownRewrites = [
  { source: "/docs.md", destination: "/docs-md" },
  { source: "/docs/:path*.md", destination: "/docs-md/:path*" },
];
