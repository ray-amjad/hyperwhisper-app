import { lazy, type ComponentType } from "react";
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
import { serializeJsonLd } from "@/lib/security/json-ld";
import { OG_IMAGES, SITE_NAME, SITE_URL } from "@/lib/site-metadata";
import { defaultLocale } from "@/src/i18n/locales";

// Keep each compiled article in its own chunk. Suspend the whole
// document until it is ready. A local fallback would stream the article
// after the footer, leaving an empty body for readers without JavaScript.
type MdxModule = {
  default: ComponentType<{ components: typeof docsMdxComponents }>;
};
const articles = Object.fromEntries(
  Object.entries(import.meta.glob<MdxModule>("/src/content/docs/**/*.mdx")).map(
    ([path, load]) => [path, lazy(load)],
  ),
);

export async function loader(args: LoaderFunctionArgs) {
  const slug = args.params.slug ?? args.params["*"] ?? "";
  const entry = findDocByPath(`${DOCS_BASE}/${slug}`);
  if (!entry) return unmatched({ ...args, params: { "*": "docs/" + slug } });
  const { title, description, canonical, operation } = loadDoc(entry);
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
      description,
      images: OG_IMAGES,
    },
  };
  const page = { metadata, entry, title, description, canonical };
  if (!operation) return page;
  const { servers, security, components } = loadSpec();
  return {
    ...page,
    endpoint: {
      operation,
      spec: { servers, security, components: { schemas: components?.schemas } },
    },
  };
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
            <Content components={docsMdxComponents} />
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
