import { Link as RouterLink } from "react-router";
import { useLocation } from "react-router";

import { BTN_GLASS, BTN_LG, BTN_WHITE } from "@/components/landing/dusk";
import { DuskPage, PageHero } from "@/components/landing/DuskPage";
import { isPortalPath } from "@/lib/is-portal-path";
import { captureDownloadClicked } from "@/src/lib/capture-seo-event";
import { isSupportedLocale } from "@/src/i18n/locales";

export type NotFoundCopy = {
  title: string;
  heading: string;
  description: string;
  home: string;
  download: string;
};

type Props = {
  copyByLocale: Record<string, NotFoundCopy>;
  fallbackLocale: string;
};

// A missing English-only page still uses the locale in the URL (#815).
export default function NotFoundContent({
  copyByLocale,
  fallbackLocale,
}: Props) {
  const { pathname } = useLocation();
  const segment = pathname.split("/")[1] ?? "";
  const locale = isSupportedLocale(segment) ? segment : fallbackLocale;
  const t = copyByLocale[locale] ?? copyByLocale[fallbackLocale];

  return (
    <DuskPage as={isPortalPath(pathname) ? "main" : "div"}>
      <PageHero
        eyebrow="404"
        lead={t.description}
        sky="night"
        title={t.heading}
      >
        <div className="flex flex-wrap items-center justify-center gap-3">
          <RouterLink className={`${BTN_WHITE} ${BTN_LG}`} to={`/${locale}`}>
            {t.home}
          </RouterLink>
          <RouterLink
            className={`${BTN_GLASS} ${BTN_LG}`}
            to={`/${locale}/download`}
            onClick={() => {
              void captureDownloadClicked({ cta: "not_found" });
            }}
          >
            {t.download}
          </RouterLink>
        </div>
      </PageHero>
    </DuskPage>
  );
}
