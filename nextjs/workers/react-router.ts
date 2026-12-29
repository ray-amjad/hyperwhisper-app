import { createRequestHandler, RouterContextProvider } from "react-router";
import { cloudflareContext } from "./load-context";
import type { Bindings } from "./platform/scope";

const handle = createRequestHandler(() => import("virtual:react-router/server-build"),import.meta.env.MODE);
export function handlePage(request: Request, env: Bindings, ctx: ExecutionContext) {
  const context = new RouterContextProvider();
  context.set(cloudflareContext,{env,ctx});
  return handle(request,context);
}
