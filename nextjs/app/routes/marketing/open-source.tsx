import { type LoaderFunctionArgs } from "react-router";
import { pageLocale } from "./localized";

import { getTranslations } from "@/src/i18n/server";

import OpenSourceContent from "@/components/open-source-content";
import { localizedPageMetadata } from "@/lib/localized-page-metadata";

// The canonical, hreflang map and og:url for this path (#843). The title and
// description stay translated per locale (#1059).
const localizedMetadata = localizedPageMetadata({ path: "/open-source" });

export async function loader({ params }: LoaderFunctionArgs) {
  const locale = pageLocale(params);
  const metadata = await localizedMetadata({
    params: Promise.resolve({ locale }),
  });
  const t = await getTranslations({ locale, namespace: "openSource" });

  const page = {
    ...metadata,
    // metaTitle already ends in "| HyperWhisper" in all 40 catalogues, so it
    // skips the layout's "%s - HyperWhisper" template, which would brand it
    // twice (#707).
    title: { absolute: t("metaTitle") },
    description: t("metaDescription"),
  };
  return { metadata: page };
}

export default function OpenSourcePage() {
  return <OpenSourceContent />;
}
