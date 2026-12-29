import { data, type LoaderFunctionArgs } from "react-router";
import { defaultLocale, isSupportedLocale } from "@/src/i18n/locales";
import { loadMessages } from "@/src/i18n/messages";
import { Missing } from "~/lib/layout";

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
