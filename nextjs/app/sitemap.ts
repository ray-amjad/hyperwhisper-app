import { MetadataRoute } from "next";

import { docsSitemapEntries } from "@/lib/docs/sitemap";
import { SITE_URL } from "@/lib/site-metadata";
import { getAllBlogPosts } from "@/src/content/blog";
import {
  buildAlternateLanguageMap,
  defaultLocale,
  locales,
} from "@/src/i18n/locales";

// Rebuilt hourly from the database, like the pages it lists. Without this the
// sitemap is rendered once and never again, and the build has
// no database, so it would hold only the code blog posts until the next
// revalidatePath from the add-blog-post webhook. scripts/cf-build.mjs also
// keeps that build-time render out of the deployed cache. A failed
// revalidation throws (src/content/blog.ts) and keeps the last good copy.
export const revalidate = 3600;

export default async function sitemap(): Promise<MetadataRoute.Sitemap> {
  const baseUrl = SITE_URL;

  // Each path must be app/[locale]<path>/page.tsx and render on every locale;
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

  const sitemap: MetadataRoute.Sitemap = [];

  // lastmod is omitted here on purpose. `new Date()` made every localized URL
  // look freshly updated on each hourly revalidate, so Google ignored lastmod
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

  // The docs (app/docs): English only with no locale prefix, so no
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
