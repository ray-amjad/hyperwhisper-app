import { createElement as element, type ReactNode } from "react";
import {
  localeOpenGraph,
  SITE_NAME,
  TWITTER_CARD,
  TWITTER_CREATOR,
  TWITTER_IMAGES,
} from "@/lib/site-metadata";

interface Image {
  url: string;
  width?: number;
  height?: number;
  alt?: string;
}
interface Robots {
  index?: boolean;
  follow?: boolean;
  googleBot?: Record<string, boolean | number | string>;
}
export interface Metadata {
  docs?: boolean;
  title?: string | { absolute: string };
  description?: string;
  alternates?: {
    canonical?: string;
    types?: Record<string, string>;
    languages?: Record<string, string>;
  };
  robots?: Robots | string | null;
  openGraph?: {
    title?: string;
    description?: string;
    url?: string;
    siteName?: string;
    images?: Image[];
    locale?: string;
    type?: string;
  };
  twitter?: {
    card?: string;
    creator?: string;
    images?: string[];
    title?: string;
    description?: string;
  };
  keywords?: string[];
  authors?: { name: string }[];
  creator?: string;
  icons?: { icon?: string; apple?: string };
  colorScheme?: string;
}
type Defaults = { title: string; description: string };
const keywords = [
  "voice transcription",
  "speech to text",
  "AI transcription",
  "macOS app",
  "Windows app",
  "Linux app",
  "whisper AI",
  "dictation software",
  "voice typing",
  "productivity tool",
  "audio transcription",
  "speech recognition",
];
function robotsText(
  values: Record<string, string | boolean | number | undefined>,
) {
  return Object.entries(values)
    .filter(([key, value]) => key !== "googleBot" && value !== undefined)
    .map(([key, value]) =>
      typeof value === "boolean"
        ? value
          ? key
          : "no" + key
        : key + ":" + value,
    )
    .join(", ");
}

// Page metadata replaces whole groups. OG and Twitter fall back to the
// resolved title only when the page's own group omits one.
export function meta(
  locale: string,
  defaults: Defaults,
  page: Metadata = {},
  mode: "page" | "missing" | "unmatched" | "invalid" | "redirect" = "page",
) {
  const tags: ReactNode[] = [];
  function tag(name: string, content?: string | number, media?: string) {
    if (content !== undefined)
      tags.push(
        element("meta", {
          key: tags.length,
          [name.startsWith("og:") ? "property" : "name"]: name,
          content: String(content),
          media,
        }),
      );
  }
  function link(rel: string, href?: string, hrefLang?: string) {
    if (href)
      tags.push(element("link", { key: tags.length, rel, href, hrefLang }));
  }
  tags.push(element("meta", { key: "charset", charSet: "utf-8" }));
  tag("viewport", "width=device-width, initial-scale=1");
  if (mode === "page" || mode === "unmatched") tag("next-size-adjust", "");
  if (!page.docs && mode !== "unmatched") {
    tag("theme-color", "white", "(prefers-color-scheme: light)");
    tag("theme-color", "black", "(prefers-color-scheme: dark)");
  }
  if (mode === "invalid" || mode === "missing" || mode === "unmatched")
    tag("robots", "noindex");
  if (mode === "invalid") return tags;

  const title =
    typeof page.title === "object"
      ? page.title.absolute
      : page.title
        ? page.title + " - " + SITE_NAME
        : defaults.title;
  tags.push(element("title", { key: "title" }, title));
  if (mode === "unmatched") return tags;
  const description = page.description ?? defaults.description;
  tag("description", description);
  tag("color-scheme", page.colorScheme);
  if (!page.docs) {
    tag("keywords", (page.keywords ?? keywords).join(","));
    for (const author of page.authors ?? [{ name: SITE_NAME }])
      tag("author", author.name);
    tag("creator", page.creator ?? SITE_NAME);
  }
  if (mode !== "missing" && page.robots !== null) {
    const robots = page.robots ?? {
      index: true,
      follow: true,
      googleBot: {
        index: true,
        follow: true,
        "max-video-preview": -1,
        "max-image-preview": "large",
        "max-snippet": -1,
      },
    };
    tag(
      "robots",
      typeof robots === "string"
        ? robots
        : robotsText({ index: robots.index, follow: robots.follow }),
    );
    if (typeof robots === "object" && robots.googleBot)
      tag("googlebot", robotsText(robots.googleBot));
  }
  link("icon", page.icons?.icon ?? "/icon/32.png");
  link("apple-touch-icon", page.icons?.apple ?? "/icon/256.png");
  link("canonical", page.alternates?.canonical);
  for (const [lang, href] of Object.entries(page.alternates?.languages ?? {}))
    link("alternate", href, lang);

  for (const [type, href] of Object.entries(page.alternates?.types ?? {}))
    tags.push(
      element("link", { key: tags.length, rel: "alternate", type, href }),
    );

  const og: NonNullable<Metadata["openGraph"]> =
    page.openGraph ??
    localeOpenGraph(locale, defaults.title, defaults.description);
  tag("og:title", og.title ?? title);
  tag("og:description", og.description ?? description);
  tag("og:url", og.url);
  tag("og:locale", og.locale);
  tag("og:site_name", og.siteName);
  tag("og:type", og.type);
  for (const image of og.images ?? []) {
    tag("og:image", image.url);
    tag("og:image:width", image.width);
    tag("og:image:height", image.height);
    tag("og:image:alt", image.alt);
  }
  const twitter: NonNullable<Metadata["twitter"]> = page.twitter ?? {
    card: TWITTER_CARD,
    creator: TWITTER_CREATOR,
    images: TWITTER_IMAGES,
  };
  tag("twitter:card", twitter.card);
  tag("twitter:creator", twitter.creator);
  tag("twitter:title", twitter.title ?? og.title ?? title);
  tag(
    "twitter:description",
    twitter.description ?? og.description ?? description,
  );
  for (const image of twitter.images ?? []) tag("twitter:image", image);
  return tags;
}
