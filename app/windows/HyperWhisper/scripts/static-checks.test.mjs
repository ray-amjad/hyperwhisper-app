import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { readFileSync } from "node:fs";
import test from "node:test";

const backend = name => readFileSync(
  new URL(`../Services/LocalApi/Backend/WindowsLocalApiBackend.${name}.cs`, import.meta.url), "utf8");

test("transcription and post-processing share one saved mode lookup", () => {
  const sources = [backend("ModeResolution"), backend("PostProcess")];
  const combined = sources.join("\n");
  assert.equal(combined.match(/ModeService\.Instance\.GetMode\(/g)?.length, 1);
  assert.equal(combined.match(/Guid\.TryParse\(modeId,/g)?.length, 1);
  for (const source of sources) assert.match(source, /LoadSavedMode\(modeId\)/);
});

test("post-processing loads the saved mode once before branching on overrides", () => {
  const source = backend("PostProcess");
  assert.equal(source.match(/LoadSavedMode\(modeId\)/g)?.length, 1);
  assert.match(source, /LoadSavedMode\(modeId\);\s*if \(!hasOverride\)/);
});

function verify(t, script, expectedExit, ...args) {
  const result = spawnSync("pwsh", ["-NoProfile", "-File", script, ...args],
    { cwd: new URL(".", import.meta.url), encoding: "utf8" });
  if (result.error?.code === "ENOENT") return t.skip("PowerShell is unavailable");
  if (result.error) throw result.error;
  assert.equal(result.status, expectedExit, result.stdout + result.stderr);
}

// -StaticOnly exits 2 when all static checks passed and the build was skipped.
test("onboarding static checks match the current sources", t =>
  verify(t, "verify_onboarding.ps1", 2, "-StaticOnly"));
test("recording duration checks match the current sources", t =>
  verify(t, "verify_recording_runaway_guard.ps1", 0));
