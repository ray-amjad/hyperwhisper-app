import { getTranslations } from "@/src/i18n/server";
import type { Locale } from "@/src/i18n/locales";
import { localizedPageMetadata } from "@/lib/localized-page-metadata";

const localizedMetadata = localizedPageMetadata({ path: "/credits" });

// The page's own title and description, from the strings the page renders as
// its heading (#707). Without them it fell back to the home page's title and
// description.
export async function creditsMetadata(locale: Locale) {
  const metadata = await localizedMetadata({
    params: Promise.resolve({ locale }),
  });
  const t = await getTranslations({ locale, namespace: "buyCredits" });

  return {
    ...metadata,
    title: t("title"),
    description: t("subtitle"),
  };
}
