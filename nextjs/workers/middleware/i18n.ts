import Negotiator from "negotiator";
import { match } from "@formatjs/intl-localematcher";
import { parse } from "hono/utils/cookie";
import { locales, defaultLocale, isSupportedLocale } from "@/src/i18n/locales";
import {
  englishOnlyRedirectPath,
  isEnglishOnlyPath,
} from "@/src/i18n/english-only";
import { redirect } from "./redirects";

const ordered = [...locales].sort((a, b) => b.length - a.length);
function preferred(headers: Headers) {
  const languages = new Negotiator({
    headers: { "accept-language": headers.get("accept-language") || undefined },
  }).languages();
  try {
    const best = match(languages, ordered, defaultLocale);
    return locales.find((l) => l.toLowerCase() === best.toLowerCase());
  } catch {
    // Invalid ranges (including the wildcard) have no matching preference.
    return undefined;
  }
}
export function hasSession(headers: Headers) {
  const cookies = parse(headers.get("cookie") ?? "");
  return !!(
    cookies["better-auth.session_token"] ||
    cookies["__Secure-better-auth.session_token"]
  );
}

export function pageUrl(request: Request) {
  const url = new URL(request.url);
  if (url.pathname.endsWith(".data")) {
    url.pathname = url.pathname.replace(/(?<=\/)_\.data$|\.data$/, "");
    url.searchParams.delete("_routes");
  }
  return url;
}

export function internationalize(request: Request, headers: Headers, url = pageUrl(request)) {
  const raw = url.pathname;
  const data = new URL(request.url).pathname.endsWith(".data");
  if (/^\/(api|models|_next|docs)(\/|$)|\./.test(raw)) return;
  const path = decodeURI(raw)
    .replaceAll("\\", "/")
    .replace(/\/{2,}/g, "/");
  const segment = path.split("/")[1];
  const prefix = ordered.find((l) => l.toLowerCase() === segment.toLowerCase());
  const rest = prefix ? path.slice(segment.length + 1) : path;
  // A stale cookie must reach the real session check. Never bounce a
  // signed-in visitor from sign-in on cookie presence alone.
  if (
    prefix === segment &&
    /^\/user(\/|$)/.test(rest) &&
    !/^\/user\/(sign-in|auth\/sign-out)(\/|$)/.test(rest) &&
    !hasSession(request.headers)
  ) {
    return redirect(
      `/${prefix}/user/sign-in?` + new URLSearchParams({ returnTo: raw }),
    );
  }
  const query = url.search ? "?" + url.searchParams.toString() : "";
  const english = englishOnlyRedirectPath(path);
  if (english) return redirect(english + query, 308);

  const cookie = parse(request.headers.get("cookie") ?? "").NEXT_LOCALE;
  const language = preferred(request.headers);
  const locale =
    prefix ??
    (cookie && isSupportedLocale(cookie)
      ? cookie
      : (language ?? defaultLocale));
  const dest = request.headers.get("sec-fetch-dest");
  if (
    !isEnglishOnlyPath(path) &&
    (!dest || dest === "document" || data) &&
    (cookie ?? language) !== locale
  ) {
    headers.append("Set-Cookie", `NEXT_LOCALE=${locale}; Path=/; SameSite=lax`);
  }
  const suffix = rest === "/" ? "" : rest;
  if (!prefix || prefix !== segment) {
    url.pathname = "/" + locale + suffix;
    return redirect(url.pathname + query);
  }
  const links = [...locales, "x-default"].map((lang) => {
    url.pathname = (lang === "x-default" ? "" : "/" + lang) + suffix;
    return `<${url.origin}${url.pathname}>; rel="alternate"; hreflang="${lang}"`;
  });
  headers.set("Link", links.join(", "));
}
