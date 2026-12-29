import { redirect, type LoaderFunctionArgs } from "react-router";
import { followRedirect } from "~/lib/navigation-redirect";
import { signInMetadata } from "~/lib/redirect.server";

import SignInClient from "./SignInClient";

import { getPortalSession } from "~/lib/session.server";
import { sanitizeReturnTo } from "@/src/lib/return-to";

// Both sides of the sign-in redirect must consult the database. A revoked
// session can leave a cookie in the browser. Redirecting on its presence
// alone would bounce between sign-in and the authenticated layout forever.
// The Worker can safely redirect in the other direction on cookie absence.
export async function loader({ params, request, url }: LoaderFunctionArgs) {
  const locale = params.locale!;
  const values = url.searchParams.getAll("returnTo");
  const returnTo = values.length === 1 ? values[0] : null;
  const session = await getPortalSession(request);

  if (session?.user) {
    const fallback = `/${locale}/user/dashboard`;
    const target = sanitizeReturnTo(
      typeof returnTo === "string" ? returnTo : null,
      fallback,
    );
    // `sanitizeReturnTo` only blocks off-origin targets, so `?returnTo=` can
    // still name this very page. Redirecting there would re-enter this branch;
    // send it to the dashboard instead so the hop count is bounded at one.

    const response = redirect(target.includes("/user/sign-in") ? fallback : target, 307);
    throw new URL(request.url).pathname.endsWith(".data")
      ? followRedirect(response)
      : response;
  }

  return {
    metadata: await signInMetadata({ params: Promise.resolve({ locale }) }),
  };
}
export default function SignIn() {
  return <SignInClient />;
}
