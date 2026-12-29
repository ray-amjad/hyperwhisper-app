import { admin } from "./admin";
import { customer } from "./customer";
import type { HttpApp } from "../mount";
import { download } from "./download";

export const groups = { download, customer, admin };

export function register(app: HttpApp) {
  app.route("/api/app/download", groups.download);
  app.route("/api/app/customer", groups.customer);
  app.route("/api/app/admin", groups.admin);
}
