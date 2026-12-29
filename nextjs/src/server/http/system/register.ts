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
  mountRouteModule(app, "/api/config", config);
  mountRouteModule(app, "/api/internal/models", models);
  mountRouteModule(app, "/models", models);
  mountRouteModule(app,"/api/internal/latency/prune",latency);
  mountRouteModule(app,"/api/internal/sessions/prune",sessions);
  mountRouteModule(app,"/api/internal/account-keys/fingerprints",fingerprints);
  mountRouteModule(app,"/api/webhooks/add-blog-post",publish);
  for (const path of ["/sitemap.xml","/docs/sitemap.xml"]) {
    app.get(path,c => edgeCache(c.req.raw,c.executionCtx as ExecutionContext,()=>sitemap(c.req.raw)));
    app.all(path,()=> new Response(null,{status:405,headers:{Allow:"GET,HEAD"}}));
  }
}
