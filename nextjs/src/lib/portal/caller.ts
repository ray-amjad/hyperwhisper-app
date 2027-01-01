import { getPortalSession } from "@/src/lib/auth";
import { isAdminSession } from "@/src/lib/session-sign-in-method";

/** Keep the session row, including its token, out of the action arguments. */
export async function screenCaller(request: Request) {
  const session = await getPortalSession(request);
  return {
    user: session?.user ?? null,
    isAdmin: isAdminSession(session),
    headers: request.headers,
    sessionId: session?.session?.id ?? null,
    signInMethod: session?.session?.signInMethod ?? null,
    signInLicenseId: session?.session?.signInLicenseId ?? null,
  };
}

type Context = Awaited<ReturnType<typeof screenCaller>>;
export type Caller = Context & { user: NonNullable<Context["user"]> };
