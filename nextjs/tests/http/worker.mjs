import { once } from "node:events";
import { mkdtempSync, readdirSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { randomBytes } from "node:crypto";
import { createRequire } from "node:module";

const secret = () => randomBytes(32).toString("hex");

export async function withWorker(appDir, port, outboundService, run) {
  process.chdir(appDir);
  Object.assign(process.env, {
    CLOUDFLARE_CF_FETCH_ENABLED: "false",
    CLOUDFLARE_LOAD_DEV_VARS_FROM_DOT_ENV: "false",
    WRANGLER_SEND_METRICS: "false",
    WRANGLER_LOG: "none",
  });
  const { unstable_startWorker } = createRequire(
    join(process.cwd(), "package.json"),
  )("wrangler");
  const persist = mkdtempSync(join(tmpdir(), "worker-http-"));
  const origin = "http://localhost:" + port;
  const vars = {
    BETTER_AUTH_URL: origin,
    BETTER_AUTH_SECRET: secret(),
    STRIPE_SECRET_KEY: "sk_" + secret(),
    STRIPE_WEBHOOK_SECRET: "whsec_" + secret(),
    HYPERWHISPER_INTERNAL_SECRET: secret(),
    CREDIT_POOL_ID_SECRET: secret(),
    HYPERWHISPER_ADMIN_MCP_TOKEN: secret(),
    CRON_SECRET: secret(),
    OUTRANK_WEBHOOK_TOKEN: secret(),
    HYPERWHISPER_CLOUD_URLS: "",
    NEXTJS_ENV: "production",
  };
  let worker;
  try {
    worker = await unstable_startWorker({
      // Supplying envFiles keeps Wrangler from loading the target's .dev.vars.
      // All of the bindings used here are disposable.
      envFiles: [join(persist, "empty.env")],
      bindings: Object.fromEntries(
        Object.entries(vars).map(([k, value]) => [
          k,
          { type: "secret_text", value },
        ]),
      ),
      dev: {
        remote: false,
        watch: false,
        inspector: false,
        persist,
        outboundService,
        server: { hostname: "127.0.0.1", port },
        logLevel: "none",
      },
    });
    await once(worker.raw, "reloadComplete", {
      signal: AbortSignal.timeout(60000),
    });
    await worker.ready;
    const db = await worker.raw.runtimes[0].mf.getD1Database(
      "DB",
      worker.config.name,
    );
    for (const file of readdirSync("drizzle-d1")
      .filter((f) => f.endsWith(".sql"))
      .sort()) {
      const statements = readFileSync(join("drizzle-d1", file), "utf8").split(
        "--> statement-breakpoint",
      );
      await db.batch(
        statements.filter((s) => s.trim()).map((s) => db.prepare(s)),
      );
    }
    const sql = async (query, ...values) =>
      (
        await db
          .prepare(query)
          .bind(...values)
          .all()
      ).results;
    await run({ origin, vars, sql });
  } finally {
    try {
      await worker?.dispose();
    } finally {
      rmSync(persist, { recursive: true, force: true });
    }
  }
}
