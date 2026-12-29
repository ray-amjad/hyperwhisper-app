import "server-only";

import YAML from "yaml";

import { splitFrontmatter, type DocFrontmatter } from "./frontmatter";
import { DOCS_ENTRIES, type DocLocated } from "./nav";
import {
  type OpenApiSpec,
  type LocatedOperation,
  listOperations,
  plainText,
} from "./openapi";

import { SITE_URL } from "@/lib/site-metadata";

// The docs sources, bundled at build time by Vite's import.meta.glob, so
// the Worker (which has no filesystem) never reads a file. Each .mdx is
// imported twice: compiled to a component by the MDX plugin in vite.config.mts,
// and as raw text (`?raw`) for the frontmatter, the .md twins and llms.txt.

const SOURCES = import.meta.glob<string>("/src/content/docs/**/*.mdx", {
  query: "?raw",
  import: "default",
  eager: true,
});
const SPEC_SOURCES = import.meta.glob<string>(
  "/public/docs/api-reference/local-api/openapi.yaml",
  { query: "?raw", import: "default", eager: true },
);

export type DocSource = DocFrontmatter & {
  entry: DocLocated;
  canonical: string;
  /** Markdown (MDX) with the frontmatter removed. */
  body: string;
  operation?: LocatedOperation;
};

let spec: OpenApiSpec | undefined;

export function loadSpec(): OpenApiSpec {
  if (!spec) {
    const raw = Object.values(SPEC_SOURCES)[0];

    if (!raw) throw new Error("docs: openapi.yaml was not bundled");
    spec = YAML.parse(raw) as OpenApiSpec;
  }

  return spec;
}

/** Title, description and Markdown of any docs entry, page or endpoint. */
export function loadDoc(entry: DocLocated): DocSource {
  const canonical = `${SITE_URL}${entry.href}`;

  if (entry.kind === "page") {
    const path = `/src/content/docs/${entry.slug}.mdx`;
    const raw = SOURCES[path];
    if (!raw) throw new Error(`docs: no ${path}`);
    const { data, body } = splitFrontmatter(raw, entry.slug);

    return { ...data, entry, canonical, body };
  }

  const operation = listOperations(loadSpec()).find(
    (op) => op.slug === entry.slug,
  );

  if (!operation) throw new Error(`docs: no operation for ${entry.slug}`);

  return {
    operation,
    title: entry.title,
    description: endpointDescription(
      entry.method,
      entry.path,
      operation.description,
    ),
    entry,
    canonical,
    body: endpointMarkdown(
      operation.method,
      operation.path,
      operation.description,
    ),
  };
}

export function endpointDescription(
  method: string,
  path: string,
  description?: string,
): string {
  return (
    plainText(description) ??
    `${method} ${path} on the HyperWhisper Local API, the HTTP server the app runs on 127.0.0.1.`
  );
}

function endpointMarkdown(method: string, path: string, description?: string) {
  return [
    `\`${method} ${path}\``,
    description?.trim(),
    `Full schema: ${SITE_URL}/docs/api-reference/local-api/openapi.yaml`,
  ]
    .filter(Boolean)
    .join("\n\n")
    .concat("\n");
}

export function loadAllDocs(): DocSource[] {
  return DOCS_ENTRIES.map((entry) => loadDoc(entry));
}
