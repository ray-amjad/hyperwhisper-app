import sitemap from "@/app/sitemap";
import docsSitemapEntries from "@/app/docs/sitemap";

function xml(text: string) {
  return text
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;")
    .replaceAll("'", "&apos;");
}

export async function GET(request: Request) {
  const docs = new URL(request.url).pathname.startsWith("/docs/");
  const entries = docs ? docsSitemapEntries() : await sitemap();
  const lines = [
    '<?xml version="1.0" encoding="UTF-8"?>',
    '<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9"' +
      (docs ? "" : ' xmlns:xhtml="http://www.w3.org/1999/xhtml"') +
      ">",
  ];
  for (const entry of entries) {
    lines.push("<url>", `<loc>${xml(entry.url)}</loc>`);
    for (const [lang, url] of Object.entries(entry.alternates?.languages ?? {}))
      lines.push(
        `<xhtml:link rel="alternate" hreflang="${lang}" href="${xml(String(url))}" />`,
      );
    if (entry.lastModified)
      lines.push(
        `<lastmod>${new Date(entry.lastModified).toISOString()}</lastmod>`,
      );
    lines.push(
      `<changefreq>${entry.changeFrequency}</changefreq>`,
      `<priority>${entry.priority}</priority>`,
      "</url>",
    );
  }
  return new Response([...lines, "</urlset>", ""].join("\n"), {
    headers: {
      "Content-Type": "application/xml",
      "Cache-Control": "public, max-age=0, must-revalidate",
    },
  });
}
