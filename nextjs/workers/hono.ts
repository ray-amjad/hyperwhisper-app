import { registerLegacy } from "@/src/server/http/app/legacy";
import { register as docs } from "@/src/server/http/docs/register";
import { register as screens } from "@/src/server/http/app/register";
import { Hono, type Context } from "hono";
import { secureResponse } from "./middleware/security";
import { register as system } from "@/src/server/http/system/register";
import { register as license } from "@/src/server/http/license/register";
import { register as portal } from "@/src/server/http/portal/register";
import { reportError } from "@/sentry.server.config";
import { edgeCache, PRIVATE } from "./middleware/edge-cache";
import { configuredRedirect, rewriteRequest } from "./middleware/redirects";
import { internationalize, pageUrl } from "./middleware/i18n";
import { guardMethods } from "./method-not-allowed";
import { handlePage } from "./react-router";
import type { AppEnv } from "./platform/scope";

function onError(error: Error, c: Context<AppEnv>) {
  reportError(error, c.req.method, c.req.routePath, "route");
  return c.json({ error: "Internal Server Error" }, 500);
}

export const inner = new Hono<AppEnv>({
  // Match static segments literally, including the portal sign-out path.
  // Keep the existing optional trailing slash for API clients.
  getPath: (request) => new URL(request.url).pathname.replace(/\/$/, "") || "/",
});
system(inner);
license(inner);
portal(inner);
screens(inner);
registerLegacy(inner);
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
  const url = pageUrl(request);
  const early = configuredRedirect(url);
  const headers = new Headers();
  const localized = early ?? internationalize(request, headers, url);
  // A fetch following an HTTP redirect would give the router an HTML document.
  // Let the router encode these redirects just like redirects from loaders.
  if (localized && c.req.path.endsWith(".data")) {
    headers.forEach((value, key) => localized.headers.append(key, value));
    return handlePage(request, c.env, c.executionCtx as ExecutionContext, localized);
  }
  // Config and locale redirects precede the old site's route headers.
  const result =
    localized ??
    (await inner.fetch(rewriteRequest(request), c.env, c.executionCtx));
  const response = localized ?? secureResponse(result);
  if (!localized) {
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
  // Locale cookies are added after the shared page has left the edge cache.
  if (cookie || (localized && (!early || url.search)))
    response.headers.set("Cache-Control", PRIVATE);

  return response;
});
