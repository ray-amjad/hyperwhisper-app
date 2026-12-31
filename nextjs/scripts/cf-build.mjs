#!/usr/bin/env node
// @ts-check
import { spawnSync } from "node:child_process";
import { readFileSync, readdirSync } from "node:fs";
import { join, basename } from "node:path";
import { fileURLToPath } from "node:url";

export const PLACEHOLDER_MARK = "cf-build-placeholder";

/** Inspect the Worker, client, static files and source maps.
 * @param {string} dir
 */
export function checkBuild(dir) {
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    const path = join(dir, entry.name);
    if (basename(path).startsWith(".dev.vars"))
      throw new Error("Local variables file in output: " + path);
    if (entry.isDirectory()) checkBuild(path);
    else if (readFileSync(path).includes(PLACEHOLDER_MARK))
      throw new Error("Build placeholder in output: " + path);
  }
}

function main() {
  // No prerendering. Server credentials are needed only when the Worker runs.
  const env = {
    NEXT_PUBLIC_SITE_URL: "https://www.hyperwhisper.com",
    ...process.env,
  };
  const collision = spawnSync(
    process.execPath,
    ["--import", "tsx", "scripts/check-route-collisions.ts"],
    { stdio: "inherit" },
  );
  if (collision.status !== 0) process.exit(collision.status ?? 1);
  const result = spawnSync(
    "react-router",
    ["build", ...process.argv.slice(2)],
    {
      env,
      stdio: "inherit",
      shell: process.platform === "win32",
    },
  );
  if (result.status !== 0) process.exit(result.status ?? 1);
  checkBuild("build");
}

if (process.argv[1] === fileURLToPath(import.meta.url)) main();
