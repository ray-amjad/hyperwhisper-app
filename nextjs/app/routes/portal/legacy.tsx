import { redirect, type LoaderFunctionArgs } from "react-router";

export function loader({ params, url }: LoaderFunctionArgs) {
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
