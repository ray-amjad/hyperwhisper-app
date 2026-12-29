import { createTranslator } from "use-intl";
import { loadMessages } from "./messages";
import type { Locale } from "./locales";

export async function getTranslations({
  locale,
  namespace,
}: {
  locale: Locale;
  namespace?: string;
}) {
  return createTranslator({
    locale,
    namespace,
    messages: (await loadMessages(
      locale,
    )) as import("use-intl").AbstractIntlMessages,
    timeZone: "UTC",
  });
}
