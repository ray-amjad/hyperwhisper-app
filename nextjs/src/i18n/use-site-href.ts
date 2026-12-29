"use client";

import { useLocale } from "use-intl";
import { useLocation } from "react-router";
import { useEffect, useState } from "react";

import { isEnglishOnlyPath, siteHref } from "./english-only";

/**
 * #1170: shared by the navbar and the footer. `nativeLinks` is true once an
 * English-only page has hydrated: its site links must then be native <a>s
 * with the hrefs siteHref gives, since a next-intl Link would prefix "en".
 */
export function useSiteHref() {
  const locale = useLocale();
  const pathname = useLocation().pathname;
  const englishOnly = isEnglishOnlyPath(pathname);
  const [cookieHeader, setCookieHeader] = useState<string | undefined>();

  // Re-read on every English-only navigation; elsewhere the cookie is unused.
  useEffect(() => {
    if (isEnglishOnlyPath(pathname)) setCookieHeader(document.cookie);
  }, [pathname]);

  return {
    nativeLinks: englishOnly && cookieHeader !== undefined,
    siteHref: (path: string) => siteHref(pathname, locale, cookieHeader, path),
  };
}
