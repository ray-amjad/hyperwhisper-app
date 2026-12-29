import { redirect, type LoaderFunctionArgs } from "react-router";

export function loader({ params, url }: LoaderFunctionArgs) {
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
