import { DOCS_ENTRIES } from "./nav";

import { SITE_URL } from "@/lib/site-metadata";

export type SitemapEntry = {
  url: string;
  lastModified?: Date;
  alternates?: {languages: Record<string, string>};
  changeFrequency: "weekly" | "daily" | "monthly";
  priority: number;
};

/** One entry per docs page and endpoint page, English only, no alternates.
 * lastmod is omitted: there is no per-page timestamp, and stamping "now"
 * would make Google ignore lastmod on the rest of the sitemap. */
export function docsSitemapEntries(): SitemapEntry[] {
  return DOCS_ENTRIES.map((entry) => ({
    url: `${SITE_URL}${entry.href}`,
    changeFrequency: "weekly",
    priority: entry.slug === "index" ? 0.8 : 0.6,
  }));
}
