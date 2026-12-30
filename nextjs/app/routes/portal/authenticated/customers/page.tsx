import { redirect, type LoaderFunctionArgs } from "react-router";
import { getPortalSession } from "~/lib/session.server";
import { isAdminSession } from "@/src/lib/session-sign-in-method";
import CustomersClient from "./CustomersClient";

const metadata = {
  title: "Customer Management",
};

export async function loader({ params, request }: LoaderFunctionArgs) {
  const locale = params.locale!;
  const session = await getPortalSession(request);
  if (!session?.user) throw redirect(`/${locale}/user/sign-in`, 307);
  if (!isAdminSession(session))
    throw redirect(`/${locale}/user/dashboard`, 307);
  return { metadata };
}

export default function CustomersPage() {
  return <CustomersClient />;
}
