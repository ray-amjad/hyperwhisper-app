import type { ThemeProviderProps } from "next-themes";

import * as React from "react";
import { HeroUIProvider } from "@heroui/system";
import { useNavigate, type NavigateOptions } from "react-router";
import { ThemeProvider as NextThemesProvider } from "next-themes";
import { useLocale } from "use-intl";

import { LazyMotion, MotionConfig, domAnimation } from "framer-motion";

import { QueryClientProvider } from "@tanstack/react-query";
import { makeQueryClient } from "@/src/lib/api/query-client";
import { DownloadModalProvider } from "@/contexts/DownloadModalContext";
import DownloadModal from "@/components/landing/DownloadModal";
import { PostHogClientProvider } from "@/contexts/PostHogProvider";
import { applyHtmlLocaleAttributes } from "@/src/i18n/locales";

export interface ProvidersProps {
  children: React.ReactNode;
  themeProps?: ThemeProviderProps;
}

// React warns when useLayoutEffect runs during server rendering, and this file
// is a client component that React also renders on the server. `window` is the
// standard discriminator: the branch is evaluated once, at module scope, so the
// hook identity never changes between renders on either side.
const useIsomorphicLayoutEffect =
  typeof window !== "undefined" ? React.useLayoutEffect : React.useEffect;

declare module "@react-types/shared" {
  interface RouterConfig {
    routerOptions: NavigateOptions;
  }
}

export function Providers({ children, themeProps }: ProvidersProps) {
  const navigate = useNavigate();
  const [client] = React.useState(makeQueryClient);
  const locale = useLocale();

  // Keep the document direction in sync with the locale provider during
  // client navigation. The server already set both attributes on full loads.
  //
  // A LAYOUT effect, not a passive one. React calls the scheduler's
  // requestPaint() at the end of the mutation and layout phase, which is BEFORE
  // the passive phase that would flush a useEffect. With useEffect the browser
  // is therefore free to paint one frame of the new locale's content under the
  // OLD dir — a visible flash of English laid out right-to-left. A layout effect
  // runs synchronously inside that same commit, so dir is already corrected when
  // the frame the user sees is produced. The work here is one attribute write on
  // a single element, so it is not enough to be worth deferring off the commit.
  useIsomorphicLayoutEffect(() => {
    applyHtmlLocaleAttributes(document.documentElement, locale);
  }, [locale]);

  return (
    <QueryClientProvider client={client}>
      <HeroUIProvider navigate={navigate}>
        <PostHogClientProvider>
          <NextThemesProvider {...themeProps}>
            <LazyMotion features={domAnimation}>
              {/* framer-motion defaults to reducedMotion "never", so without this
                  every entrance animation plays at full strength for a visitor
                  who has turned on the OS "Reduce motion" setting (#701).
                  "user" follows prefers-reduced-motion: transform and layout
                  motion is skipped, opacity fades are kept. */}
              <MotionConfig reducedMotion="user">
                <DownloadModalProvider>
                  {children}
                  <DownloadModal />
                </DownloadModalProvider>
              </MotionConfig>
            </LazyMotion>
          </NextThemesProvider>
        </PostHogClientProvider>
      </HeroUIProvider>
    </QueryClientProvider>
  );
}
