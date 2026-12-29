import { data, redirect, type LoaderFunctionArgs } from "react-router";
import { getPortalSession } from "~/lib/session.server";
import { isAdminSession } from "@/src/lib/session-sign-in-method";

// The portal views are migrated separately. Perform their existing access
// checks before resolving the view, even on a standalone data request.
export async function loader({ params, request, url }: LoaderFunctionArgs) {
  const session = await getPortalSession(request);
  if (!session?.user) throw redirect(`/${params.locale}/user/sign-in`, 307);
  if (!url.pathname.endsWith("/dashboard") && !isAdminSession(session))
    throw redirect(`/${params.locale}/user/dashboard`, 307);
  throw data(null, { status: 404 });
}
export default function Access() {
  return null;
}
