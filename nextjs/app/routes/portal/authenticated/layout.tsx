import {
  Outlet,
  redirect,
  useLoaderData,
  useLocation,
  useNavigation,
  type LoaderFunctionArgs,
  type ShouldRevalidateFunction,
} from "react-router";
import { getPortalSession } from "~/lib/session.server";
import TableLoading from "./customers/loading";
import DashboardLoading from "./dashboard/loading";
import { isAdminSession } from "@/src/lib/session-sign-in-method";
import { UserProvider } from "@/components/user/UserContext";
import SessionRefresher from "@/components/user/SessionRefresher";
import UserSidebar from "@/components/user/UserSidebar";
import UserHeader from "@/components/user/UserHeader";
import { PANEL_BG } from "@/components/user/panel-styles";

/**
 * User Portal Layout
 *
 * Unified layout for all authenticated users (customers and admins).
 *
 * Features:
 * - Server-side authentication check
 * - Admin detection: the admin role, on a session proven by email
 * - Conditional sidebar (only for admins)
 * - Header with user info and sign-out
 * - UserProvider context for child components
 * - SessionRefresher: browser-side session read so the rolling session cookie
 *   gets re-issued (a Server Component cannot set cookies), and so an open tab
 *   whose session was revoked server-side leaves the portal instead of showing
 *   a stale, signed-in UI
 *
 * Layout Variations:
 * - Admins: Full-width with sidebar on left (a menu bar on top below md)
 * - Regular users: Centered content with max-width (like customer portal)
 */
export async function loader({ params, request }: LoaderFunctionArgs) {
  const locale = params.locale!;
  const session = await getPortalSession(request);
  if (!session?.user) throw redirect(`/${locale}/user/sign-in`, 307);
  return {
    locale,
    email: session.user.email || "",
    isAdmin: isAdminSession(session),
  };
}

export const shouldRevalidate: ShouldRevalidateFunction = ({
  currentParams,
  nextParams,
  formMethod,
}) =>
  currentParams.locale !== nextParams.locale ||
  (!!formMethod && formMethod !== "GET");

export default function UserLayout() {
  const { email, locale, isAdmin } = useLoaderData<typeof loader>();
  const user = { email };
  const { pathname } = useLocation();
  const nextPath = useNavigation().location?.pathname;
  const loadingDashboard = nextPath === `/${locale}/user/dashboard`;
  const tablePage = (path?: string) =>
    isAdmin &&
    (path === `/${locale}/user/customers` ||
      path === `/${locale}/user/devices`);
  const loadingTable = tablePage(nextPath);

  return (
    <UserProvider email={email} isAdmin={isAdmin}>
      <SessionRefresher locale={locale} />
      <div className={`min-h-screen ${PANEL_BG}`}>
        <div className="flex flex-col md:flex-row">
          {/* Sidebar - Only visible for admins. Below md it is a menu bar
              above the content (#1330). */}
          {isAdmin && <UserSidebar locale={locale} />}

          {/* Main Content. min-w-0 lets the column shrink to the viewport, so
              a long masked Account Key truncates on a phone (#1328) and a wide
              admin table scrolls inside its own wrapper (#1330). */}
          <div className="flex-1 flex flex-col min-h-screen min-w-0">
            <UserHeader user={user} locale={locale} isAdmin={isAdmin} />
            <main
              className={`flex-1 ${
                isAdmin
                  ? "p-4 sm:p-6 lg:p-8"
                  : "w-full max-w-4xl mx-auto px-4 sm:px-6 py-8 md:py-10"
              }`}
            >
              {/* The admin document included both the table fallback and the
                  resolved page. Keep the fallback ready for sidebar navigation. */}
              {(loadingTable || tablePage(pathname)) && (
                <div hidden={!loadingTable}>
                  <TableLoading />
                </div>
              )}
              {loadingDashboard ? (
                <DashboardLoading />
              ) : (
                !loadingTable && <Outlet />
              )}
            </main>
          </div>
        </div>
      </div>
    </UserProvider>
  );
}
