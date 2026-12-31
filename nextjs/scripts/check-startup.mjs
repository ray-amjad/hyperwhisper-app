// Wrangler profiles the dry-run upload in a separate local isolate. It cannot
// see Worker secrets or .dev.vars. Exercise the normal runtime validators with
// disposable bindings passed only to the profiler's dry run.
import { randomBytes } from "node:crypto";
import { execFileSync } from "node:child_process";
import { mkdtempSync, rmSync, readFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

const value = () => randomBytes(32).toString("hex");
const vars = {
  BETTER_AUTH_URL: "https://example.test",
  BETTER_AUTH_SECRET: value(),
  STRIPE_SECRET_KEY: "sk_" + value(),
  STRIPE_WEBHOOK_SECRET: "whsec_" + value(),
  CRON_SECRET: value(),
  OUTRANK_WEBHOOK_TOKEN: value(),
};
const args = Object.entries(vars).map(([key, val]) => `--var ${key}:${val}`).join(" ");
const dir = mkdtempSync(join(tmpdir(), "worker-profile-"));
try {
  const outfile = join(dir, "startup.cpuprofile");
  execFileSync(process.execPath, [
    "node_modules/wrangler/bin/wrangler.js", "check", "startup",
    "--args=" + args, "--outfile", outfile,
  ], { stdio: "inherit" });
  const { nodes, samples, timeDeltas } = JSON.parse(readFileSync(outfile, "utf8"));
  const idle = new Set(nodes.filter(n => n.callFrame.functionName === "(idle)").map(n => n.id));
  const active = timeDeltas.reduce((sum, us, i) => sum + (idle.has(samples[i]) ? 0 : us), 0);
  if (active >= 1_000_000) throw new Error("Worker startup took at least one second of active time");
} finally {
  rmSync(dir, { recursive: true, force: true });
}
