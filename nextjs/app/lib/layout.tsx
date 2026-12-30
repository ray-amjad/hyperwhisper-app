import { IntlProvider, useLocale, useMessages } from "use-intl";
import type { ReactNode } from "react";
import { Providers } from "~/providers";
import LayoutWrapper from "@/components/layout/LayoutWrapper";
import NotFoundContent, {
  type NotFoundCopy,
} from "@/components/layout/NotFoundContent";
import { fontSans } from "@/config/fonts";

export type LocaleData = {
  locale: string;
  messages: Record<string, unknown>;
  unmatched?: boolean;
};
export function LocaleLayout({
  locale,
  messages,
  children,
}: LocaleData & { children: ReactNode }) {
  return (
    <IntlProvider locale={locale} messages={messages} timeZone="UTC">
      <Providers themeProps={{ attribute: "class", defaultTheme: "dark" }}>
        <div
          className={`min-h-screen text-foreground bg-background font-sans antialiased ${fontSans.variable}`}
          data-locale={locale}
        >
          <LayoutWrapper>{children}</LayoutWrapper>
        </div>
      </Providers>
    </IntlProvider>
  );
}

export function Missing() {
  const locale = useLocale();
  const copy = useMessages().notFound as NotFoundCopy;
  return (
    <NotFoundContent
      copyByLocale={{ [locale]: copy }}
      fallbackLocale={locale}
    />
  );
}
