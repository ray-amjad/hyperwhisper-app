import { LocaleLayout } from "~/lib/layout";
import {
  data,
  Outlet,
  type LoaderFunctionArgs,
  type ShouldRevalidateFunction,
} from "react-router";
import { isSupportedLocale } from "@/src/i18n/locales";
import { loadMessages } from "@/src/i18n/messages";

export async function loader({ params }: LoaderFunctionArgs) {
  const locale = params.locale ?? "";
  if (!isSupportedLocale(locale)) throw data(null, { status: 404 });
  return { locale, messages: await loadMessages(locale) };
}

export const shouldRevalidate: ShouldRevalidateFunction = ({
  currentParams,
  nextParams,
  formMethod,
}) =>
  currentParams.locale !== nextParams.locale ||
  (!!formMethod && formMethod !== "GET");

export default function Locale({
  loaderData,
}: {
  loaderData: Awaited<ReturnType<typeof loader>>;
}) {
  return (
    <LocaleLayout {...loaderData}>
      <Outlet />
    </LocaleLayout>
  );
}
