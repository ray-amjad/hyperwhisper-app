import type { Hono } from "hono";
import type { AppEnv } from "@/workers/platform/scope";

type Handler<P> = (
  request: Request,
  args: { params: Promise<P> },
) => Promise<Response> | Response;
const methods = ["GET", "POST", "PUT", "PATCH", "DELETE", "OPTIONS"] as const;
export type HttpApp = Hono<AppEnv>;

export function mountRouteModule<P extends Record<string, string>>(
  app: HttpApp,
  path: string,
  module: Partial<Record<(typeof methods)[number], Handler<P>>>,
) {
  for (const method of methods) {
    const handle = module[method];
    if (handle)
      app.on(method, path, (c) =>
        handle(c.req.raw, { params: Promise.resolve(c.req.param() as P) }),
      );
  }
}
