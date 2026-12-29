import { findDocBySlug, slugFromSegments } from "@/lib/docs/nav";
import type { HttpApp } from "../mount";
import { GET as markdown } from "./markdown";
import { GET as llms } from "./llms.txt/route";
import { GET as full } from "./llms-full.txt/route";

export function register(app: HttpApp) {
  app.get("/docs-md/*", async (c, next) => {
    const path = new URL(c.req.url).pathname.slice("/docs-md".length);
    const slug = path ? path.slice(1).split("/") : [];
    if (path === "/index" || !findDocBySlug(slugFromSegments(slug)))
      return next();
    const response = await markdown(c.req.raw, {
      params: Promise.resolve({ slug }),
    });
    response.headers.set("Cache-Control", "s-maxage=31536000");
    return response;
  });
  for (const [path, handler] of [
    ["/docs/llms.txt", llms],
    ["/docs/llms-full.txt", full],
  ] as const) {
    app.get(path, () => {
      const response = handler();
      response.headers.set("Cache-Control", "s-maxage=31536000");
      return response;
    });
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
