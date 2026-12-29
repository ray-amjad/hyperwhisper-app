import { requestScope } from "@/lib/platform/request-scope";

async function deferred(task: () => Promise<void>) {
  // Register the work with waitUntil before the task starts.
  await Promise.resolve();
  await task();
}

/** Keep the invocation alive while the task settles. The task handles its own errors. */
export function afterResponse(task: () => Promise<void>): void {
  requestScope()?.ctx.waitUntil(deferred(task));
}
