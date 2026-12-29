import { createRequestHandler, RouterContextProvider } from "react-router";
import { redirectDocument } from "~/lib/redirect.server";
import { navigationRedirect } from "~/lib/navigation-redirect";
import { cloudflareContext } from "./load-context";
import { PRIVATE } from "./middleware/edge-cache";
import type { Bindings } from "./platform/scope";

const handle = createRequestHandler(
  () => import("virtual:react-router/server-build"),
  import.meta.env.MODE,
);
export async function handlePage(
  request: Request,
  env: Bindings,
  ctx: ExecutionContext,
  redirect?: Response,
) {
  const context = new RouterContextProvider();
  if (redirect) context.set(navigationRedirect, redirect);
  context.set(cloudflareContext, { env, ctx });
  const url = new URL(request.url);
  // The old document renderer accepted non-GET requests as reads. Resource
  // methods have already been dispatched or rejected by Hono.
  const document =
    !url.pathname.endsWith(".data") &&
    !["GET", "HEAD"].includes(request.method);
  const result = await handle(
    document
      ? new Request(url, { headers: request.headers, signal: request.signal })
      : request,
    context,
  );
  if (request.method === "OPTIONS" && result.status !== 404)
    return new Response(null, { status: 400 });
  const portal = /^\/[^/]+\/user\/(sign-in|dashboard|customers|devices)(?:\.data)?$/.test(url.pathname);
  if (url.pathname.endsWith(".data")) {
    if (redirect || portal) result.headers.set("Cache-Control", PRIVATE);
    return result;
  }
  const response = await redirectDocument(url, result);
  if (response.status === 307)
    response.headers.set("Content-Type", "text/html; charset=utf-8");
  if (
    response.status === 307 &&
    /^\/[^/]+\/(customer\/dashboard|manage-billing|user)$/.test(url.pathname)
  )
    response.headers.set("Cache-Control", "s-maxage=31536000");
  else if (response.status === 307 || portal)
    response.headers.set("Cache-Control", PRIVATE);
  return response;
}
