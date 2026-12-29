import { lazy, Suspense, type ComponentType } from "react";
import { Link, useLoaderData, type LoaderFunctionArgs } from "react-router";
import DocsLayout from "./layout";
import { Missing } from "~/lib/layout";
import { loader as unmatched } from "../system/not-found";
import type { Metadata } from "~/lib/meta";

import { EndpointPage } from "@/components/docs/EndpointPage";
import { docsMdxComponents } from "@/components/docs/mdx-components";
import { docsPageJsonLd } from "@/lib/docs/json-ld";
import { loadDoc, loadSpec } from "@/lib/docs/content";
import { DOCS_BASE, findDocByPath, prevNext } from "@/lib/docs/nav";
import { listOperations } from "@/lib/docs/openapi";
import { serializeJsonLd } from "@/lib/security/json-ld";
import { OG_IMAGES, SITE_NAME, SITE_URL } from "@/lib/site-metadata";
import { defaultLocale } from "@/src/i18n/locales";

// Keep each compiled article in its own chunk. The server awaits Suspense
// before sending the document, including headings and inactive tab panels.
type MdxModule = {
  default: ComponentType<{ components: typeof docsMdxComponents }>;
};
const articles = Object.fromEntries(
  Object.entries(import.meta.glob<MdxModule>("/src/content/docs/**/*.mdx")).map(
    ([path, load]) => [path, lazy(load)],
  ),
);

export async function loader(args: LoaderFunctionArgs) {
  const entry = findDocByPath(args.url.pathname);
  if (!entry) return unmatched(args);
  const { title, description, canonical } = loadDoc(entry);
  const metadata: Metadata = {
    docs: true,
    robots: { index: true, follow: true },
    title,
    description,
    alternates: {
      canonical,
      types: { "text/markdown": canonical + ".md" },
    },
    openGraph: {
      type: "article",
      siteName: SITE_NAME,
      locale: "en_US",
      url: canonical,
      title: `${title} - ${SITE_NAME}`,
      description: description,
      images: OG_IMAGES,
    },
  };
  if (entry.kind === "endpoint") {
    const { servers, security, components, paths } = loadSpec();
    const operation = listOperations({ paths }).find(
      (op) => op.slug === entry.slug,
    );
    if (!operation) return unmatched(args);
    return {
      metadata,
      entry,
      title,
      description,
      canonical,
      endpoint: {
        operation,
        spec: {
          servers,
          security,
          components: { schemas: components?.schemas },
        },
      },
    };
  }
  return { metadata, entry, title, description, canonical };
}

export default function DocsPage() {
  const doc = useLoaderData<typeof loader>();
  if ("unmatched" in doc) return <Missing />;
  const { entry } = doc;
  const { prev, next } = prevNext(entry.slug);
  const crumbs = [
    { name: "Home", url: `${SITE_URL}/${defaultLocale}` },
    { name: "Docs", url: `${SITE_URL}${DOCS_BASE}` },
    ...(entry.slug === "index"
      ? []
      : [{ name: doc.title, url: doc.canonical }]),
  ];

  const Content = articles[`/src/content/docs/${entry.slug}.mdx`];
  return (
    <DocsLayout>
      <script
        dangerouslySetInnerHTML={{
          __html: serializeJsonLd(
            docsPageJsonLd({
              title: doc.title,
              description: doc.description,
              canonical: doc.canonical,
              crumbs,
            }),
          ),
        }}
        type="application/ld+json"
      />
      <article className="docs-article">
        <header className="docs-header">
          <nav aria-label="Breadcrumb" className="docs-crumbs">
            <ol>
              <li>
                <Link to={DOCS_BASE}>Docs</Link>
              </li>
              {entry.groups.map((group) => (
                <li key={group}>{group}</li>
              ))}
            </ol>
          </nav>
          <h1>{doc.title}</h1>
          {/* An endpoint's description is its body's first paragraph. */}
          {entry.kind === "page" ? (
            <p className="docs-lead">{doc.description}</p>
          ) : null}
        </header>
        <div className="docs-body">
          {"endpoint" in doc && doc.endpoint ? (
            <EndpointPage {...doc.endpoint} />
          ) : (
            <Suspense fallback={null}>
              <Content components={docsMdxComponents} />
            </Suspense>
          )}
        </div>
      </article>
      {prev || next ? (
        <nav aria-label="Previous and next page" className="docs-pager">
          {prev ? (
            <Link className="docs-pager-prev" to={prev.href}>
              <span className="docs-pager-label">Previous</span>
              <span>{prev.title}</span>
            </Link>
          ) : (
            <span />
          )}
          {next ? (
            <Link className="docs-pager-next" to={next.href}>
              <span className="docs-pager-label">Next</span>
              <span>{next.title}</span>
            </Link>
          ) : (
            <span />
          )}
        </nav>
      ) : null}
    </DocsLayout>
  );
}
