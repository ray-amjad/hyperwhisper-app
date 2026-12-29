import { auth } from "@/src/lib/auth";

/**
 * User Sign Out
 *
 * Signs the user out via Better Auth and redirects to sign-in page.
 */
export async function POST(
  request: Request,
  { params }: { params: Promise<{ locale: string }> }
): Promise<Response> {
  const { locale } = await params;

  // Revoke session via Better Auth and capture set-cookie header
  const signOutResponse = await auth.api.signOut({
    headers: request.headers,
    asResponse: true,
  });

  const redirect = new Response(null, {
    status: 307,
    headers: { location: new URL(`/${locale}/user/sign-in`, request.url).href },
  });
  for (const cookie of signOutResponse.headers.getSetCookie()) {
    redirect.headers.append("set-cookie", cookie.replace("; Max-Age=0; Path=/", "; Path=/; Max-Age=0").replace("SameSite=Lax","SameSite=lax"));
  }
  if (signOutResponse.headers.getSetCookie().length === 0) {
    // Fallback: manually clear the session cookie
    redirect.headers.set(
      "set-cookie",
      "better-auth.session_token=; Max-Age=0; Path=/; HttpOnly; SameSite=Lax"
    );
  }

  return redirect;
}
