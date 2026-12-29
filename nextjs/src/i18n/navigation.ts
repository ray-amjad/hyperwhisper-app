import { createElement, forwardRef } from "react";
import {
  Link as RouterLink,
  redirect as routerRedirect,
  useLocation,
  useNavigate,
  type LinkProps,
} from "react-router";
import { useLocale } from "use-intl";
import { isSupportedLocale } from "./locales";

type Destination = { href: string; locale: string };
const documentPath =
  /^\/(?:api(?:\/|$)|models(?:\/|$)|docs(?:\/|$)|[^?#]*\.[^/?#]+(?:[?#]|$))/;
export function getPathname({ href, locale }: Destination) {
  if (!href.startsWith("/") || href.startsWith("//") || documentPath.test(href))
    return href;
  return "/" + locale + href.replace(/^\/(?=[?#]|$)/, "");
}
type Props = Omit<LinkProps, "to" | "prefetch"> & {
  href: string;
  locale?: string;
  prefetch?: boolean;
};
export const Link = forwardRef<HTMLAnchorElement, Props>(function Link(
  { href, locale, prefetch, ...props },
  ref,
) {
  const current = useLocale();
  return createElement(RouterLink, {
    ...props,
    ref,
    to: getPathname({ href, locale: locale ?? current }),
    reloadDocument: props.reloadDocument ?? documentPath.test(href),
    hrefLang: locale ?? props.hrefLang,
    prefetch: prefetch ? "intent" : "none",
  });
});
export function usePathname() {
  const { pathname } = useLocation();
  const [, locale, ...rest] = pathname.split("/");
  return isSupportedLocale(locale) ? "/" + rest.join("/") : pathname;
}
export function useRouter() {
  const navigate = useNavigate();
  const current = useLocale();
  const go =
    (replace: boolean) =>
    (
      href: string,
      {
        locale = current,
        scroll = true,
      }: { locale?: string; scroll?: boolean } = {},
    ) => {
      if (locale !== current)
        document.cookie = `NEXT_LOCALE=${encodeURIComponent(locale)}; Path=/; SameSite=Lax`;
      const to = getPathname({ href, locale });
      if (documentPath.test(href) || /^(?:[\w+.-]+:|\/\/)/.test(href)) {
        if (replace) location.replace(to);
        else location.assign(to);
        return;
      }
      return navigate(to, { replace, preventScrollReset: !scroll });
    };
  return {
    push: go(false),
    replace: go(true),
    back: () => navigate(-1),
    forward: () => navigate(1),
  };
}
export function redirect(destination: Destination): never {
  throw routerRedirect(getPathname(destination), 307);
}
