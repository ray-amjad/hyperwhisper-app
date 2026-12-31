import {
  data,
  redirect,
  type LoaderFunctionArgs,
  useLoaderData,
} from "react-router";

import { getPortalSession } from "~/lib/session.server";

import UserDashboardClient from "./UserDashboardClient";

import { getTranslations } from "@/src/i18n/server";
import { isSupportedLocale } from "@/src/i18n/locales";
import { canRotateAccountKeys } from "@/src/lib/session-sign-in-method";

export async function loader({ params, request }: LoaderFunctionArgs) {
  const locale = params.locale!;
  const session = await getPortalSession(request);

  if (!session?.user) throw redirect(`/${locale}/user/sign-in`, 307);
  if (!isSupportedLocale(locale)) throw data(null, { status: 404 });

  const t = await getTranslations({ locale, namespace: "accountDashboard" });

  return {
    metadata: { title: t("pageTitle") },
    email: session.user.email || "",
    canRotateKeys: canRotateAccountKeys(session.session.signInMethod),
  };
}

export default function UserDashboardPage() {
  const { email, canRotateKeys } = useLoaderData<typeof loader>();
  return <UserDashboardClient user={{ email }} canRotateKeys={canRotateKeys} />;
}
