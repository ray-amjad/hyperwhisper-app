import { route, type RouteConfig, type RouteConfigEntry } from "@react-router/dev/routes";
import { marketing } from "./routes/marketing/routes";
import { docs } from "./routes/docs/routes";
import { portal } from "./routes/portal/routes";
import { system } from "./routes/system/routes";

// Only the locale prefix is normalized, before route matching.
function exact(entry: RouteConfigEntry): RouteConfigEntry {
  return {
    ...entry,
    caseSensitive: true,
    children: entry.children?.map(exact),
  };
}

export default [
  ...docs,
  route(":locale", "routes/locale.tsx", [...marketing, ...portal]),
  ...system,
].map(exact) satisfies RouteConfig;
