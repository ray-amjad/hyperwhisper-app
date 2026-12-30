import {
  requestStorage,
  type RequestScope,
} from "@/lib/platform/request-scope";

export type Bindings = RequestScope["env"];
export type AppEnv = { Bindings: Bindings };

export function withRequestScope<T>(
  request: Request,
  env: Bindings,
  ctx: ExecutionContext,
  run: () => T,
) {
  return requestStorage.run(
    { request, env, ctx, cf: request.cf as RequestScope["cf"] },
    run,
  );
}
