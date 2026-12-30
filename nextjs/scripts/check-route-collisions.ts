import { readFileSync, readdirSync } from "node:fs";
import { join } from "node:path";
import type { RouteConfigEntry } from "@react-router/dev/routes";
import routes from "../app/routes";

// /api is reserved in full, including aliases registered in loops. Other
// resource paths are literals in register.ts. Compare dynamic segments
// positionally, so a change of param name cannot hide a collision.
const resources = new Set<string>();
const normalize = (path: string) =>
  path
    .replace(/^\/+|\/+$/g, "")
    .replace(/:[^/]+/g, ":")
    .toLowerCase();
const root = "src/server/http";
for (const file of readdirSync(root, { recursive: true, encoding: "utf8" })) {
  if (!file.endsWith("/register.ts")) continue;
  const source = readFileSync(join(root, file), "utf8");
  for (const [, path] of source.matchAll(/["'](\/[^"'\s]*)["']/g)) {
    if (path !== "/" && !path.startsWith("/api/"))
      resources.add(normalize(path));
  }
}
function check(entries: RouteConfigEntry[], parent = "") {
  for (const route of entries) {
    const path = normalize(parent + "/" + (route.path ?? ""));
    if (
      path === "api" ||
      path.startsWith("api/") ||
      resources.has(path) ||
      [...resources].some(
        (resource) =>
          resource.endsWith("/*") && path.startsWith(resource.slice(0, -1)),
      )
    )
      throw new Error(`Page ${route.file} collides with HTTP route /${path}`);
    if (route.children) check(route.children, path);
  }
}
check(routes);
