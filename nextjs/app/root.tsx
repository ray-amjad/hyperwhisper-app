import "@/styles/globals.css";
import "./styles/fonts/inter.css";
import sans from "./styles/fonts/5f7025a340c0f0da-s.p.27fa3ydrbgk29.woff2?url";
import {
  Outlet,
  type MiddlewareFunction,
  useLocation,
  useMatches,
  useRouteError,
  isRouteErrorResponse,
} from "react-router";
import { useEffect, useLayoutEffect, useState } from "react";
import { fontSans } from "@/config/fonts";
import HtmlDocument from "@/components/layout/HtmlDocument";
import { LocaleLayout, Missing, type LocaleData } from "./lib/layout";
import { meta, type Metadata } from "./lib/meta";
import GlobalError from "./global-error";
import PageError from "./routes/marketing/error";
import english from "@/messages/en.json";

import { loader as unmatchedPage } from "./routes/system/not-found";
import { documentHydrated } from "./lib/chunk-recovery";
import { followRedirect, navigationRedirect } from "./lib/navigation-redirect";

// Run even when a navigation requests only a subset of the matched loaders.
export const middleware: MiddlewareFunction[] = [
  async (args) => {
    const response = args.context.get(navigationRedirect);

    if (response) return followRedirect(response);
    // The router decodes before matching. Static segments (including docs)
    // used to match literally. Only blog post slugs are dynamic here.
    const path = args.url.pathname;

    if (path.includes("%") && !/^\/[^/%]+\/blog\/[^/]+$/.test(path))
      throw await unmatchedPage({ ...args, params: { "*": path.slice(1) } });
  },
];

export const links = () => [
  {
    rel: "preload",
    href: sans,
    as: "font",
    type: "font/woff2",
    crossOrigin: "anonymous" as const,
  },
];

function Document({ failure }: { failure?: unknown }) {
  const { pathname, search } = useLocation();

  // On a page change, cleanup runs before ScrollRestoration's layout effect
  // and this parent effect runs after it. Hash-only clicks keep smooth scrolling
  // enabled, even when the router scrolls before the browser sets :target.
  useLayoutEffect(() => {
    const root = document.documentElement;

    root.setAttribute("data-smooth-scroll", "");

    return () => {
      root.removeAttribute("data-smooth-scroll");
      // Chromium can reuse the old style for scrollTo(0, 0) unless it
      // resolves the new scroll behavior before the router calls it.
      void getComputedStyle(root).scrollBehavior;
    };
  }, [pathname, search]);

  const matches = useMatches();
  const values = matches.map(
    (m) =>
      m.loaderData as
        | (Partial<LocaleData> & { metadata?: Metadata })
        | undefined,
  );
  const errorData = isRouteErrorResponse(failure)
    ? (failure.data as LocaleData | null)
    : null;
  const unmatchedError = errorData?.unmatched ? errorData : undefined;
  const loaded =
    unmatchedError ??
    (values.find((v) => v?.messages) as LocaleData | undefined);
  const { locale, messages, unmatched } = loaded ?? {
    locale: "en",
    messages: english,
  };
  const page = values.at(-1)?.metadata;
  const [ready, setReady] = useState(false);
  useEffect(() => setReady(true), []);
  const missing =
    !unmatchedError && isRouteErrorResponse(failure) && failure.status === 404;
  const mode = missing
    ? loaded
      ? "missing"
      : "invalid"
    : unmatched
      ? "unmatched"
      : "page";
  // A segment 404 used to send only the head before the client rendered
  // the localized boundary. An unmatched URL sends its full document.
  const shell = !missing || ready;
  const head = meta(
    locale,
    messages.metadata as typeof english.metadata,
    missing || unmatched
      ? { title: (messages.notFound as typeof english.notFound).title }
      : page,
    mode,
  );
  return (
    <HtmlDocument
      locale={shell ? locale : undefined}
      head={head}
      bodyClassName={`font-sans antialiased ${fontSans.variable}`}
    >
      {shell &&
        (failure || unmatched ? (
          <LocaleLayout locale={locale} messages={messages}>
            {missing || unmatchedError ? (
              <Missing />
            ) : failure ? (
              <PageError
                error={failure as Error}
                reset={() => location.reload()}
              />
            ) : (
              <Outlet />
            )}
          </LocaleLayout>
        ) : (
          <Outlet />
        ))}
    </HtmlDocument>
  );
}
export default function App() {
  const { pathname } = useLocation();
  useEffect(() => documentHydrated(pathname), [pathname]);

  return <Document />;
}
export function ErrorBoundary() {
  const error = useRouteError();
  const matches = useMatches();
  if (
    (isRouteErrorResponse(error) && error.status === 404) ||
    matches.some((m) => m.id === "routes/locale" && m.loaderData)
  )
    return <Document failure={error} />;
  return <GlobalError error={error as Error} retry={() => location.reload()} />;
}
