import type { HttpApp } from "../mount";
import { download } from "./download";

export const groups = { download };

export function register(app: HttpApp) {
  for (const [name, group] of Object.entries(groups))
    app.route("/api/app/" + name, group);
}
