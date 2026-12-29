import { register as docs } from "@/src/server/http/docs/register";
import { register as screens } from "@/src/server/http/app/register";
import { Hono, type Context } from "hono";
import { securityHeaders } from "@/config/security-headers.mjs";
import { register as system } from "@/src/server/http/system/register";
import { register as license } from "@/src/server/http/license/register";
import { register as portal } from "@/src/server/http/portal/register";
import { reportError } from "@/sentry.server.config";
import { edgeCache, PRIVATE } from "./middleware/edge-cache";
import { configuredRedirect, rewriteRequest } from "./middleware/redirects";
import { internationalize } from "./middleware/i18n";
import { guardMethods } from "./method-not-allowed";
import { handlePage } from "./react-router";
import type { AppEnv } from "./platform/scope";

function onError(error: Error, c: Context<AppEnv>) {
  reportError(error, c.req.method, c.req.routePath, "route");
  return c.json({ error: "Internal Server Error" }, 500);
}

export const inner = new Hono<AppEnv>({ strict: false });
system(inner);
license(inner);
portal(inner);
screens(inner);
guardMethods(inner);
docs(inner);
inner.all("*", async (c) => {
  const ctx = c.executionCtx as ExecutionContext;
  const request = c.req.raw;
  return edgeCache(request, ctx, () => handlePage(request, c.env, ctx));
});
inner.onError(onError);

export const outer = new Hono<AppEnv>({ strict: false });
outer.onError(onError);
outer.all("*", async (c) => {
  const request = c.req.raw;
  const early = configuredRedirect(new URL(request.url));
  if (early) return early;
  const headers = new Headers();
  const localized = internationalize(request, headers);
  // Config and locale redirects precede the old site's route headers.
  const result =
    localized ??
    (await inner.fetch(rewriteRequest(request), c.env, c.executionCtx));
  const response = new Response(result.body, result);
  if (!localized) {
    for (const { key, value } of securityHeaders)
      response.headers.set(key, value);
    if (
      (response.status === 404 || response.status >= 500) &&
      !response.headers.has("Cache-Control")
    ) {
      response.headers.set("Cache-Control", PRIVATE);
    }
  }
  // Dynamic page redirects merged the locale cookie twice. Preserve the wire format.
  const cookie = headers.get("set-cookie");
  if (
    cookie &&
    result.status === 307 &&
    result.headers.get("cache-control") === PRIVATE
  )
    response.headers.append("set-cookie", cookie);
  headers.forEach((value, key) => {
    if (key === "link") response.headers.set(key, value);
    else response.headers.append(key, value);
  });
  return response;
});
