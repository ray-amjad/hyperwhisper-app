import { mountRouteModule, type HttpApp } from "../mount";
import * as credits from "../api/checkout/credits/route";
import * as profile from "../api/customer/profile/route";
import * as nearestRegion from "../api/geo/nearest-region/route";
import * as admin from "../api/mcp/admin/route";
import * as grantLicense from "../api/internal/grant-license/route";
import * as grantedEmails from "../api/internal/granted-emails/route";
import * as latency from "../api/internal/latency/route";
import * as licensesForEmail from "../api/internal/licenses-for-email/route";
import * as stripe from "../api/webhooks/stripe/route";
import * as signOut from "./sign-out/route";

export function register(app: HttpApp) {
  mountRouteModule(app, "/api/checkout/credits", credits);
  mountRouteModule(app, "/api/customer/profile", profile);
  mountRouteModule(app, "/api/geo/nearest-region", nearestRegion);
  mountRouteModule(app, "/api/mcp/admin", admin);
  mountRouteModule(app, "/api/internal/grant-license", grantLicense);
  mountRouteModule(app, "/api/internal/granted-emails", grantedEmails);
  mountRouteModule(app, "/api/internal/latency", latency);
  mountRouteModule(app, "/api/internal/licenses-for-email", licensesForEmail);
  mountRouteModule(app, "/api/webhooks/stripe", stripe);
  mountRouteModule(app, "/:locale/user/auth/sign-out", signOut);
}
