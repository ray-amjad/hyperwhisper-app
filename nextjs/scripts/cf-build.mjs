#!/usr/bin/env node
// @ts-check
import { spawnSync } from "node:child_process";
import { existsSync, readdirSync, readFileSync, rmSync, statSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";

export const PLACEHOLDER_MARK = "cf-build-placeholder";

/** Variables some module needs at import time; never real values. */
export const BUILD_PLACEHOLDERS = Object.freeze({
  // Not a secret: the real public origin, so nothing rendered at build can
  // point anywhere else. Override in nextjs-deploy.yml if needed.
  BETTER_AUTH_URL: "https://www.hyperwhisper.com",
  STRIPE_SECRET_KEY: `sk_${PLACEHOLDER_MARK}`,
  STRIPE_WEBHOOK_SECRET: `whsec_${PLACEHOLDER_MARK}`,
  BETTER_AUTH_SECRET: `${PLACEHOLDER_MARK}-0000000000000000000000000000`,
  CRON_SECRET: PLACEHOLDER_MARK,
  OUTRANK_WEBHOOK_TOKEN: PLACEHOLDER_MARK,
});

// Files under `dir` (recursively) that contain `needle`.
/**
 * @param {string} dir
 * @param {string} needle
 * @returns {string[]}
 */
function filesContaining(dir, needle) {
  if (!existsSync(dir)) return [];
  const hits = [];
  for (const name of readdirSync(dir)) {
    const path = join(dir, name);
    const stat = statSync(path);
    if (stat.isDirectory()) {
      if (name === "cache" || name === "node_modules") continue;
      hits.push(...filesContaining(path, needle));
    } else if (stat.size < 20_000_000 && readFileSync(path, "latin1").includes(needle)) {
      hits.push(path);
    }
  }
  return hits;
}

function main() {
  /** @type {NodeJS.ProcessEnv} */
  const env = { NEXT_PUBLIC_SITE_URL: "https://www.hyperwhisper.com", ...process.env, SKIP_ENV_VALIDATION: "1" };
  for (const [name, value] of Object.entries(BUILD_PLACEHOLDERS)) {
    if (!env[name]) (/** @type {Record<string, string>} */ (env))[name] = value;
  }

  const result = spawnSync("react-router", ["build", ...process.argv.slice(2)], {
    env,
    stdio: "inherit",
    shell: process.platform === "win32",
  });
  if (result.status !== 0) process.exit(result.status ?? 1);

  // The Vite plugin emits a preview-only copy. Wrangler reads the original
  // at dev time. No local vars file may ship in either build directory.
  rmSync("build/server/.dev.vars", { force: true });
  const leaked = filesContaining("build", PLACEHOLDER_MARK);
  for (const file of readdirSync("build", { recursive: true, encoding: "utf8" })) {
    if (/(^|[\\/])\.dev\.vars/.test(file)) leaked.push(file);
  }
  if (leaked.length) throw new Error("Unexpected build inputs in output: " + leaked.join(", "));
}

if (process.argv[1] === fileURLToPath(import.meta.url)) main();
