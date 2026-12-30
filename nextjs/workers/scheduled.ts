import { CRON_JOBS } from "@/config/cron-jobs.mjs";
import { reportError } from "@/sentry.server.config";
import { inner } from "./hono";
import { withRequestScope, type Bindings } from "./platform/scope";

export async function scheduled(
  controller: ScheduledController,
  env: Bindings,
  ctx: ExecutionContext,
) {
  try {
    const path = CRON_JOBS[controller.cron];

    if (!path) {
      throw new Error(`No job for cron "${controller.cron}"`);
    }
    if (!env.CRON_SECRET) {
      throw new Error(`CRON_SECRET is not set; ${path} would answer 401`);
    }

    const request = new Request(`https://www.hyperwhisper.com${path}`, {
      headers: { authorization: `Bearer ${env.CRON_SECRET}` },
    });
    const response = await withRequestScope(request, env, ctx, () =>
      inner.fetch(request, env, ctx),
    );
    const body = await response.text();

    if (!response.ok) {
      // A thrown error marks the cron invocation failed in Workers Logs.
      throw new Error(`${path} -> ${response.status}: ${body.slice(0, 500)}`);
    }
    // Workers Logs is the only record a cron run leaves.
    // eslint-disable-next-line no-console
    console.log(
      JSON.stringify({
        event: "cron",
        path,
        status: response.status,
        body: body.slice(0, 500),
      }),
    );
  } catch (error) {
    reportError(
      error,
      "SCHEDULED",
      CRON_JOBS[controller.cron] ?? "cron",
      "scheduled",
      ctx,
    );
    throw error;
  }
}
