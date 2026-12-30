import { AsyncLocalStorage } from "node:async_hooks";

export interface RequestScope {
  request: Request;
  env: Record<string, unknown> & { DB?: object; CRON_SECRET?: string };
  ctx: { waitUntil(task: Promise<unknown>): void };
  cf?: { colo?: unknown };
}

export const requestStorage = new AsyncLocalStorage<RequestScope>();

/** Scripts and node tests can run without a Worker. */
export function requestScope() {
  return requestStorage.getStore();
}
