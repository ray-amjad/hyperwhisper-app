import { data, type LoaderFunctionArgs } from "react-router";
import { isSupportedLocale } from "@/src/i18n/locales";
import type { Metadata } from "~/lib/meta";

export function pageLocale({ locale = "" }: LoaderFunctionArgs["params"]) {
  if (!isSupportedLocale(locale)) throw data(null, { status: 404 });
  return locale;
}

export function localizedLoader(
  metadata: (props: {
    params: Promise<{ locale: string }>;
  }) => Promise<Metadata>,
) {
  return async ({ params }: LoaderFunctionArgs) => ({
    metadata: await metadata({
      params: Promise.resolve({ locale: pageLocale(params) }),
    }),
  });
}
