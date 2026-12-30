import "./node-env";
import { DurableObject } from "cloudflare:workers";
import {
  isMalformedPath,
  malformedPathResponse,
} from "@/lib/cloudflare/malformed-path";
import { outer } from "./hono";
import { withRequestScope, type Bindings } from "./platform/scope";
import { scheduled } from "./scheduled";

// Keep the existing bindings reversible until the rollback window closes.
export class DOQueueHandler extends DurableObject {}
export class DOShardedTagCache extends DurableObject {}

export default {
  async fetch(request, env, ctx) {
    const url = new URL(request.url);
    if (!env.DB) return new Response("Service Unavailable", { status: 503 });
    if (isMalformedPath(url.pathname)) return malformedPathResponse();
    if (
      ["GET", "HEAD"].includes(request.method) &&
      (url.hostname === "hyperwhisper.com" ||
        (url.hostname === "www.hyperwhisper.com" && url.protocol === "http:"))
    ) {
      url.host = "www.hyperwhisper.com";
      url.protocol = "https:";
      return Response.redirect(url, 308);
    }
    const clean = new Request(request);
    clean.headers.delete("x-forwarded-for");
    clean.headers.delete("x-real-ip");
    return withRequestScope(clean, env, ctx, () =>
      outer.fetch(clean, env, ctx),
    );
  },
  scheduled,
} satisfies ExportedHandler<Bindings>;
