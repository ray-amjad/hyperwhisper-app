import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { readFileSync } from "node:fs";
import test from "node:test";

const read = path => readFileSync(new URL(path, import.meta.url), "utf8");
const backend = name => read(`../Services/LocalApi/Backend/WindowsLocalApiBackend.${name}.cs`);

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

test("post-processing delegates bad-request key verdicts to the core", () => {
  const service = read("../Services/CloudProviderHealthService.cs");
  const probe = service.match(/Task<ProviderHealth> PerformPostProcessingHealthCheckAsync\(.*?\n    \}/s)[0];
  assert.ok(probe.includes("MapPostProcessingHealthStatus(provider, response.StatusCode)"));
  const grading = service.match(/ProviderHealth MapPostProcessingHealthStatus\(.*?\n    \}/s)[0];
  assert.ok(grading.includes("HyperwhisperCoreMethods.ParseHealthResponse("));
  assert.doesNotMatch(probe + grading, /PostProcessingProvider\./);
});

test("dictation stop delegates result, formatting and delivery before restore and persistence", () => {
  const source = read("../ViewModels/MainViewModel.cs");
  const stop = source.match(/public async Task StopRecordingAndTranscribeAsync\(\).*?\n    \}/s)[0];
  assert.ok(stop.split("\n").length <= 330, "keep the stop flow at 330 lines or fewer");
  let previous = -1;
  for (const call of ["ApplyTranscriptionResult", "WindowsTranscriptionLabels.Stamp", "PrepareInsertText",
    "DeliverInsertTextAsync", "SettleClipboard", "UpdateTranscript", "StartRecordingCompression",
    "ShowPasteEndState", "ReportUndeliveredTranscript", "EnsureTranscriptTerminalStatus"]) {
    const index = stop.indexOf(call + "(");
    assert.ok(index > previous, call + " missing or out of order");
    previous = index;
  }
  assert.equal(source.match(/ReportUndeliveredTranscript\(\);/g)?.length, 2);
  assert.match(source, /case ClipboardAfterDelivery\.RestoreUserContent:\s+_pasteService\?\.ScheduleClipboardRestore\(\);/);
});

function verify(t, script, expectedExit, fallback, ...args) {
  const result = spawnSync("pwsh", ["-NoProfile", "-File", script, ...args],
    { cwd: new URL(".", import.meta.url), encoding: "utf8" });
  if (result.error?.code === "ENOENT") {
    t.diagnostic("PowerShell unavailable. Checking the affected patterns in Node.");
    return fallback(read(script));
  }
  if (result.error) throw result.error;
  assert.equal(result.status, expectedExit, result.stdout + result.stderr);
}

// -StaticOnly exits 2 when all static checks passed and the build was skipped.
test("onboarding static checks match the current sources", t =>
  verify(t, "verify_onboarding.ps1", 2, script => {
    assert.ok(script.includes(String.raw`Where-Object { $_.Line -notmatch '^\s*//' }`));
    assert.ok(script.includes("[regex]::Matches((Read-Text $BaseResx),"));

    const server = read("../Services/LocalApi/LocalApiServer.cs");
    const gates = [...script.matchAll(/Assert-Wired \$serverSource "([^"]+)"/g)];
    assert.equal(gates.length, 2);
    for (const [, gate] of gates) assert.ok(server.includes(gate), gate);

    const dpi = script.match(/Assert-Wired \$windowCode "(DpiChanged [^"]+)"/);
    assert.ok(dpi && read("../Views/Windows/OnboardingWindow.xaml.cs").includes(dpi[1]), "DpiChanged");

    const viewModel = read("../ViewModels/MainViewModel.cs");
    const delivery = [...script.matchAll(/\$viewModelSource -match '([^']+)'/g)];
    assert.equal(delivery.length, 2);
    for (const [, pattern] of delivery) assert.ok(new RegExp(pattern).test(viewModel), pattern);
  }, "-StaticOnly"));

test("recording duration checks match the current sources", t =>
  verify(t, "verify_recording_runaway_guard.ps1", 0, script => {
    const viewModel = read("../ViewModels/MainViewModel.cs");
    const checks = [...script.matchAll(/-Content \$WindowsViewModel `\s+-Pattern (['"])(.+?)\1 `/g)];
    assert.equal(checks.length, 4);
    for (const [, , pattern] of checks) assert.ok(new RegExp(pattern, "s").test(viewModel), pattern);
  }));
