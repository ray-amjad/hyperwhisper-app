import { admin } from "./admin";
import { customer } from "./customer";
import type { HttpApp } from "../mount";
import { download } from "./download";

export const groups = { download, customer, admin };

export function register(app: HttpApp) {
  app.route("/api/app/download", groups.download);
  app.route("/api/app/customer", groups.customer);
  app.route("/api/app/admin", groups.admin);
  // Unknown operations still return a screen error. Leave unsupported methods
  // on known operations to the worker's method guard.
  app.use("/api/app/*", async (c, next) => {
    if (c.req.matchedRoutes.some((r) => r.path === c.req.path)) return next();
    return c.json({ error: { code: "NOT_FOUND", message: "Not found" } }, 404);
  });
}
