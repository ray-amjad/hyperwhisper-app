import type { HttpApp } from "@/src/server/http/mount";

// Install after all handlers, before the document fallback. Hono handles
// HEAD via GET. Only the automatic OPTIONS response advertised Allow.
export function guardMethods(app: HttpApp) {
  const paths = new Map<string, Set<string>>();
  for (const { path, method } of app.routes) {
    if (method === "ALL") continue;
    const allowed = paths.get(path) ?? new Set(["OPTIONS"]);
    allowed.add(method);
    if (method === "GET") allowed.add("HEAD");
    paths.set(path, allowed);
  }
  for (const [path, methods] of paths) {
    const Allow = [...methods].sort().join(", ");
    app.all(
      path,
      (c) =>
        new Response(
          null,
          c.req.method === "OPTIONS"
            ? { status: 204, headers: { Allow } }
            : { status: 405 },
        ),
    );
  }
}
