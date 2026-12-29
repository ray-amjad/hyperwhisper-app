import { redirect, type LoaderFunctionArgs } from "react-router";

import { getPortalSession } from "~/lib/session.server";

export async function loader({ params, url, request }: LoaderFunctionArgs) {
  const [, locale, ...tail] = url.pathname.split("/");
  const path = tail.join("/");
  const query = new URLSearchParams();
  if (path === "checkout") {
    const key =
      url.searchParams.get("id") ?? url.searchParams.get("license_key");
    if (key) query.set("license_key", key);
    const code = url.searchParams.get("code");
    if (code) query.set("code", code);
  }
  // These account aliases always forward, regardless of session state.
  if (path !== "checkout") await getPortalSession(request);
  const to =
    path === "checkout"
      ? "credits"
      : path === "customer"
        ? "user"
        : path === "customer/sign-in"
          ? "user/sign-in"
          : "user/dashboard";
  throw redirect(
    `/${params.locale ?? locale}/${to}${query.size ? "?" + query : ""}`,
    307,
  );
}
export default function Legacy() {
  return null;
}
