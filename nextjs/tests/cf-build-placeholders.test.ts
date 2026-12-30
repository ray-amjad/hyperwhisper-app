import assert from "node:assert/strict";
import { mkdtempSync, mkdirSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";

import { checkBuild, PLACEHOLDER_MARK } from "../scripts/cf-build.mjs";

test("build checks nested assets and maps for legacy secret placeholders and local bindings", (t) => {
  const dir = mkdtempSync(join(tmpdir(), "worker-output-"));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  for (const target of ["server", "client"]) {
    const assets = join(dir, target, "assets");
    mkdirSync(assets, { recursive: true });
    const file = join(assets, "module.js.map");
    for (const prefix of ["sk_", "whsec_", ""]) {
      writeFileSync(file, prefix + PLACEHOLDER_MARK);
      assert.throws(() => checkBuild(dir), /placeholder/);
    }
    writeFileSync(file, "https://www.hyperwhisper.com");
    assert.doesNotThrow(() => checkBuild(dir));
    const vars = join(dir, target, ".dev.vars");
    writeFileSync(vars, "");
    assert.throws(() => checkBuild(dir), /variables file/);
    rmSync(vars);
  }
});
