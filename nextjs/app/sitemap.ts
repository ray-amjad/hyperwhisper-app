import { docsSitemapEntries, type SitemapEntry } from "@/lib/docs/sitemap";
import { SITE_URL } from "@/lib/site-metadata";
import { getAllBlogPosts } from "@/src/content/blog";
import {
  buildAlternateLanguageMap,
  defaultLocale,
  locales,
} from "@/src/i18n/locales";

// The edge cache refreshes this list after 60 seconds. Let database
// failures propagate so a failed refresh preserves the last good copy.
export default async function sitemap(): Promise<SitemapEntry[]> {
  const baseUrl = SITE_URL;

  // Each path must be a marketing route and render on every locale;
  // tests/sitemap-routes.test.ts fails tools/check.sh when one does not.
  const pages = [
    "", // home page
    "/download",
    "/support",
    "/credits",
    "/open-source",
    "/linux",
    "/older-versions",
    "/legal/privacy-policy",
    "/legal/terms-of-service",
    "/legal/refund-policy",
  ];

  const sitemap: SitemapEntry[] = [];

  // lastmod is omitted here on purpose. `new Date()` made every localized URL
  // look freshly updated on each refresh, so Google ignored lastmod
  // for the whole sitemap — including rewritten blog posts.
  pages.forEach((page) => {
    locales.forEach((locale) => {
      sitemap.push({
        url: `${baseUrl}/${locale}${page}`,
        changeFrequency: "weekly",
        priority: page === "" ? 1 : 0.8,
        alternates: {
          languages: {
            ...buildAlternateLanguageMap(baseUrl, page),
            "x-default": `${baseUrl}/${defaultLocale}${page}`,
          },
        },
      });
    });
  });

  // English only, like blog posts: these pages 404 on every other locale, so
  // they must stay out of the 40-locale loop above and carry no `alternates`.
  sitemap.push({
    url: `${baseUrl}/en/blog`,
    changeFrequency: "weekly",
    priority: 0.8,
  });
  sitemap.push({
    url: `${baseUrl}/en/choosing-a-model`,
    changeFrequency: "weekly",
    priority: 0.8,
  });
  sitemap.push({
    url: `${baseUrl}/en/latency`,
    changeFrequency: "daily",
    priority: 0.6,
  });

  // The docs (app/routes/docs): English only with no locale prefix, so no
  // alternates. One entry per page in lib/docs/nav.ts, the same list
  // /docs/sitemap.xml serves.
  sitemap.push(...docsSitemapEntries());

  const blogPosts = await getAllBlogPosts();

  blogPosts.forEach((post) => {
    if (post.locale !== "en") return;
    const url = `${baseUrl}/en/blog/${post.slug}`;
    const lastModified =
      parseSitemapDate(post.frontMatter.updated) ??
      parseSitemapDate(post.frontMatter.date);

    sitemap.push({
      url,
      ...(lastModified ? { lastModified } : {}),
      changeFrequency: "monthly",
      priority: 0.7,
    });
  });

  return sitemap;
}

/** A real content timestamp, or undefined — never "now". */
function parseSitemapDate(value: string | undefined): Date | undefined {
  if (!value) return undefined;
  const parsed = new Date(value);
  return Number.isNaN(parsed.getTime()) ? undefined : parsed;
}
