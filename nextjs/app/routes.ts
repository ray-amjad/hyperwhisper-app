import { route, type RouteConfig } from "@react-router/dev/routes";
import { marketing } from "./routes/marketing/routes";
import { docs } from "./routes/docs/routes";
import { portal } from "./routes/portal/routes";
import { system } from "./routes/system/routes";

export default [
  ...docs,
  route(":locale","routes/locale.tsx",[...marketing,...portal]),
  ...system,
] satisfies RouteConfig;
