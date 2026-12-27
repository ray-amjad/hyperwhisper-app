import { isSupportedLocale } from "@/src/i18n/locales";

/**
 * `/en/user` and everything under it: the signed-in portal and its sign-in
 * page. `/en/users` and a blog slug that starts with "user" are not it.
 */
export function isPortalPath(pathname: string): boolean {
  const [, locale, section] = pathname.split("/");

  return isSupportedLocale(locale ?? "") && section === "user";
}
