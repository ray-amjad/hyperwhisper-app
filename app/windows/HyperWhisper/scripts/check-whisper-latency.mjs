// Run with node check-whisper-latency.mjs <scratch log> on a Windows GPU rig.
// Use large-v3-turbo, Vulkan, auto-paste and no post-processing. Dictate the
// same 1.1 s clip twice after launch and twice after the five-minute idle exit.
// Read only existing timing markers. Never print log lines or transcript text.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";

const takes = [];
let toggle, start, stop, idle = false, loads = 0, vulkan = false;
for (const line of readFileSync(process.argv[2], "utf8").split(/\r?\n/)) {
  const match = /^\[(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3})\]/.exec(line);
  if (!match) continue;
  const time = Date.parse(match[1].replace(" ", "T") + "Z");
  if (line.includes("WhisperWorkerClient: Loading ggml-large-v3-turbo.bin ")) loads++;
  if (/WhisperWorkerClient: Model loaded \(runtime vulkan/i.test(line)) vulkan = true;
  if (line.includes("WhisperWorkerClient: Idle for 5 min; stopping")) {
    assert.equal(takes.length, 2, "expected two takes before idle");
    idle = true;
    vulkan = false;
  }
  // Include dispatch time for the toggle hotkey. Hook-only shortcuts have no WM_HOTKEY.
  if (line.includes("KeyboardShortcutService: WM_HOTKEY triggered 'toggle'")) toggle = time;
  if (line.includes("Recording: StartRecordingAsync invoked")) {
    start = toggle ?? time;
    toggle = undefined;
  }
  if (line.includes("TranscriptionFlow: StopRecordingAndTranscribeAsync invoked")) {
    stop = toggle ?? time;
    toggle = undefined;
  }
  if (line.includes("SmartPasteService: Sent Ctrl+V")) {
    assert.ok(vulkan && loads === (idle ? 2 : 1), "expected one Vulkan load per pair");
    assert.ok(stop - start >= 900 && stop - start <= 1300 && time >= stop, "expected a short dictation");
    takes.push(time - stop);
    start = stop = undefined;
    if (takes.length === 4) break;
  }
}
assert.ok(idle && takes.length === 4, "expected launch, warm, idle reload and warm measurements");
console.log("Stop to paste (ms)", takes);
assert.ok(takes[0] <= takes[1] + 300, "launch exceeded warm by over 300 ms");
assert.ok(takes[2] <= takes[3] + 300, "idle reload exceeded warm by over 300 ms");
