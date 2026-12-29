import { edgeCache } from "@/workers/middleware/edge-cache";
import { findDocBySlug, slugFromSegments } from "@/lib/docs/nav";
import type { HttpApp } from "../mount";
import { GET as markdown } from "./markdown";
import { GET as llms } from "./llms.txt/route";
import { GET as full } from "./llms-full.txt/route";

export function register(app: HttpApp) {
  app.get("/docs-md/*", async (c, next) => {
    const path = new URL(c.req.url).pathname.slice("/docs-md".length);
    // Markdown routes are static. Match literally before slugFromSegments decodes.
    if (path.includes("%")) return next();
    const slug = path ? path.slice(1).split("/") : [];
    if (path === "/index" || !findDocBySlug(slugFromSegments(slug)))
      return next();
    return edgeCache(c.req.raw, c.executionCtx as ExecutionContext, () =>
      markdown(c.req.raw, { params: Promise.resolve({ slug }) }),
    );
  });
  for (const [path, handler] of [
    ["/docs/llms.txt", llms],
    ["/docs/llms-full.txt", full],
  ] as const) {
    app.get(path, (c) =>
      edgeCache(c.req.raw, c.executionCtx as ExecutionContext, async () =>
        handler(),
      ),
    );
    app.all(
      path,
      () =>
        new Response(new TextEncoder().encode("Method Not Allowed"), {
          status: 405,
          headers: { Allow: "GET,HEAD" },
        }),
    );
  }
}
