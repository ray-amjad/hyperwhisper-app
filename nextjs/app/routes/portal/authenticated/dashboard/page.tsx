import { redirect, type LoaderFunctionArgs, useLoaderData } from "react-router";
import { getPortalSession } from "~/lib/session.server";
import { canRotateAccountKeys } from "@/src/lib/session-sign-in-method";
import UserDashboardClient from "./UserDashboardClient";

const metadata = {
  title: "My Account",
};

export async function loader({ params, request }: LoaderFunctionArgs) {
  const locale = params.locale!;
  const session = await getPortalSession(request);
  if (!session?.user) throw redirect(`/${locale}/user/sign-in`, 307);
  return {
    metadata,
    email: session.user.email || "",
    canRotateKeys: canRotateAccountKeys(session.session.signInMethod),
  };
}

export default function UserDashboardPage() {
  const { email, canRotateKeys } = useLoaderData<typeof loader>();
  return <UserDashboardClient user={{ email }} canRotateKeys={canRotateKeys} />;
}
