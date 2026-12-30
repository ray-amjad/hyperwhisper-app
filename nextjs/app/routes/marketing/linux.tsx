import { type LoaderFunctionArgs, useLoaderData } from "react-router";
import { pageLocale } from "./localized";

import { getTranslations } from "@/src/i18n/server";

import LinuxPageContent, {
  LINUX_FAQ_KEYS,
} from "@/components/linux/linux-page-content";
import { localizedPageMetadata } from "@/lib/localized-page-metadata";
import { serializeJsonLd } from "@/lib/security/json-ld";

// The canonical, hreflang map and og:url for this path (#843). The title and
// description stay translated per locale.
const localizedMetadata = localizedPageMetadata({ path: "/linux" });

export async function loader({ params }: LoaderFunctionArgs) {
  const locale = pageLocale(params);
  const metadata = await localizedMetadata({
    params: Promise.resolve({ locale }),
  });
  const t = await getTranslations({ locale, namespace: "linuxPage" });

  const page = {
    ...metadata,
    // metaTitle already names HyperWhisper (English leads with the Wispr Flow
    // query), so it skips the layout's "%s - HyperWhisper" template (#707).
    title: { absolute: t("metaTitle") },
    description: t("metaDescription"),
  };
  const jsonLd = {
    "@context": "https://schema.org",
    "@type": "FAQPage",
    mainEntity: LINUX_FAQ_KEYS.map((key) => ({
      "@type": "Question",
      name: t(`faq${key}Question`),
      acceptedAnswer: {
        "@type": "Answer",
        text: t(`faq${key}Answer`),
      },
    })),
  };

  return { metadata: page, jsonLd };
}

export default function LinuxPage() {
  const { jsonLd } = useLoaderData<typeof loader>();
  return (
    <>
      <script
        dangerouslySetInnerHTML={{ __html: serializeJsonLd(jsonLd) }}
        type="application/ld+json"
      />
      <LinuxPageContent />
    </>
  );
}
