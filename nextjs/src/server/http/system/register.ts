import { GET as robots } from "@/app/robots";
import * as auth from "../api/auth/route";
import * as checkout from "../api/checkout/route";
import * as download from "../api/download/route";
import { GET as sitemap } from "./sitemap";
import { edgeCache } from "@/workers/middleware/edge-cache";
import * as latency from "../api/internal/latency/prune/route";
import * as sessions from "../api/internal/sessions/prune/route";
import * as fingerprints from "../api/internal/account-keys/fingerprints/route";
import * as publish from "../api/webhooks/add-blog-post/route";
import { mountRouteModule, type HttpApp } from "../mount";
import * as config from "../api/config/route";
import * as models from "../models/route";

export function register(app: HttpApp) {
  mountRouteModule(app, "/api/auth/*", auth);
  mountRouteModule(app, "/api/checkout", checkout);
  mountRouteModule(app, "/api/download", download);
  mountRouteModule(app, "/api/config", config);
  mountRouteModule(app, "/api/internal/models", models);
  mountRouteModule(app, "/models", models);
  mountRouteModule(app, "/api/internal/latency/prune", latency);
  mountRouteModule(app, "/api/internal/sessions/prune", sessions);
  mountRouteModule(
    app,
    "/api/internal/account-keys/fingerprints",
    fingerprints,
  );
  mountRouteModule(app, "/api/webhooks/add-blog-post", publish);
  for (const path of ["/sitemap.xml", "/docs/sitemap.xml", "/robots.txt"]) {
    app.get(path, (c) =>
      edgeCache(c.req.raw, c.executionCtx as ExecutionContext, () =>
        path === "/robots.txt" ? Promise.resolve(robots()) : sitemap(c.req.raw),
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
