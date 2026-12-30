import { redirect, type LoaderFunctionArgs } from "react-router";

import { getPortalSession } from "~/lib/session.server";

export async function loader({ params, url, request }: LoaderFunctionArgs) {
  // Legacy account addresses forward regardless of session state.
  if (!url.pathname.endsWith("/checkout")) await getPortalSession(request);
  const [, locale, ...tail] = url.pathname.split("/");
  const path = tail.join("/");
  const to =
    path === "customer"
      ? "user"
      : path === "customer/sign-in"
        ? "user/sign-in"
        : "user/dashboard";
  throw redirect(`/${params.locale ?? locale}/${to}`, 307);
}
export default function Legacy() {
  return null;
}
