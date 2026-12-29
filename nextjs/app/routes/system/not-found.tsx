import { data, type LoaderFunctionArgs } from "react-router";
import { defaultLocale, isSupportedLocale } from "@/src/i18n/locales";
import { loadMessages } from "@/src/i18n/messages";
import { Missing } from "~/lib/layout";

// The unmatched document includes the navbar icon even without a locale
// prefix. Locale middleware replaces the preload with hreflang links.
export function headers() {
  return { Link: '</icon/128.png>; rel=preload; as="image"' };
}

export async function loader({ params }: LoaderFunctionArgs) {
  const path = params["*"] ?? "";
  const first = path.split("/")[0];
  const locale =
    !path.includes(".") && isSupportedLocale(first) ? first : defaultLocale;
  return data(
    { locale, messages: await loadMessages(locale), unmatched: true },
    { status: 404 },
  );
}
export default Missing;
