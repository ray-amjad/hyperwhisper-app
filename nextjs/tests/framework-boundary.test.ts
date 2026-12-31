import assert from "node:assert/strict";
import { readFileSync, readdirSync } from "node:fs";
import { join, relative } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import ts from "typescript";

const root = fileURLToPath(new URL("..", import.meta.url));
const retired = /^(?:next|next-intl|@next|@opennextjs|@sentry\/nextjs|@trpc|eslint-config-next|server-only)(?:\/|$)/;
const ignored = new Set(["node_modules", "build", "coverage", "public", "drizzle", "drizzle-d1"]);

function imports(dir: string, violations: string[]) {
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    if (entry.name.startsWith(".") || ignored.has(entry.name)) continue;
    const path = join(dir, entry.name);
    if (entry.isDirectory()) imports(path, violations);
    else if (/\.[cm]?[jt]sx?$/.test(path)) {
      const source = readFileSync(path, "utf8");
      // Only the temporary old-tab adapter may expose the retired endpoint.
      if (/\/api\/trpc\b/.test(source) && path !== join(root, "src/server/http/app/legacy.ts"))
        violations.push(relative(root, path) + " uses the retired endpoint");
      const info = ts.preProcessFile(source, true, true);
      for (const { fileName } of [...info.importedFiles, ...info.typeReferenceDirectives]) {
        if (retired.test(fileName)) violations.push(relative(root, path) + " imports " + fileName);
      }
    }
  }
}

test("package dependencies and source imports exclude the retired web stack", () => {
  const manifest = JSON.parse(readFileSync(join(root, "package.json"), "utf8"));
  const violations: string[] = [];
  for (const group of ["dependencies", "devDependencies", "peerDependencies", "optionalDependencies", "overrides"]) {
    for (const [name, version] of Object.entries(manifest[group] ?? {})) {
      if (retired.test(name) || retired.test(String(version).replace(/^npm:/, "").replace(/(?<!^)@.*$/, "")))
        violations.push(group + " " + name);
    }
  }
  imports(root, violations);
  assert.deepEqual(violations, []);
});
