import { requestScope } from "@/lib/platform/request-scope";

/** Keep the invocation alive while the task settles. The task handles its own errors. */
export function afterResponse(task: () => Promise<void>): void {
  requestScope()?.ctx.waitUntil(Promise.resolve().then(task));
}
