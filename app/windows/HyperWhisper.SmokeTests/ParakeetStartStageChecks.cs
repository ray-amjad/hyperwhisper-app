// HOW FAR A PARAKEET ENGINE GOT BEFORE ITS START FAILED (issue #3284)
//
// The engine's stderr never leaves the machine, so a start-failure report carries a
// fixed slug instead, picked from the engine's own constant log lines.

using System.IO;
using HyperWhisper.Models;
using HyperWhisper.Services;

namespace HyperWhisper.SmokeTests;

internal static class ParakeetStartStageChecks
{
    public static void RunAll(Action<string, Action> run)
    {
        run("Parakeet: each engine start-up line maps to its stage slug, unknown text to other, and a crash groups by exit code (#3284)", () =>
        {
            foreach (var (line, stage) in new[]
            {
                // tools/parakeet-engine/main.cpp
                ("[WARN] Ignoring an invalid --dml-adapter-luid value", "args_invalid"),
                ("[ERROR] Missing required argument: --model <directory>", "args_invalid"),
                ("[ERROR] Unknown --engine value: x", "args_invalid"),
                ("[ERROR] Unknown --provider value: x", "args_invalid"),
                ("[ERROR] Unknown --segment-join value: x", "args_invalid"),
                ("[ERROR] Engine nemotron_ml requires sherpa-onnx >= 1.13.3", "engine_incompatible"),
                ("[INFO] Engine: nemo_transducer", "args_parsed"),
                (@"[INFO] Model directory: C:\Users\example\m", "args_parsed"),
                ("[INFO] Language: auto-detected by Parakeet TDT (not applied)", "args_parsed"),
                ("[ERROR] Nemotron model validation failed: tokens.txt", "model_invalid"),
                ("[INFO] DirectML adapter: DXGI index 1", "directml_adapter"),
                ("[WARN] No DXGI adapter has the requested LUID; sherpa-onnx will use adapter 0", "directml_adapter"),
                ("[WARN] Could not redirect the DirectML adapter; sherpa-onnx will use adapter 0", "directml_adapter"),
                ("[INFO] Attempting DirectML provider...", "directml_attempt"),
                ("[INFO] DirectML provider initialized successfully", "directml_ok"),
                ("[WARN] DirectML failed, falling back to CPU provider...", "cpu_fallback"),
                ("[INFO] Parakeet: CPU provider requested by the host", "cpu_attempt"),
                ("[INFO] Qwen3: forcing CPU provider (DirectML disabled by design)", "cpu_attempt"),
                ("[INFO] CPU provider initialized successfully", "cpu_ok"),
                ("[INFO] Online Nemotron recognizer initialized (cpu)", "cpu_ok"),
                ("[ERROR] Failed to create online (Nemotron) recognizer", "recognizer_failed"),
                ("[ERROR] Failed to create Qwen3 offline recognizer", "recognizer_failed"),
                ("[ERROR] Failed to create offline recognizer with any provider", "recognizer_failed"),
                ("[INFO] VAD model loaded successfully", "vad_loaded"),
                ("[WARN] Failed to load VAD model, proceeding without VAD", "vad_failed"),
                ("[INFO] Daemon is ready, entering main loop...", "ready"),
                // tools/parakeet-engine-dotnet/Program.cs
                ("[WARN] Parakeet provider directml failed: x", "cpu_fallback"),
                ("[WARN] Parakeet provider cpu failed: x", "recognizer_failed"),
                ("[ERROR] Failed to initialize daemon: x", "other"),
                // Not the engine's own words
                (@"C:\Users\example\m\encoder.onnx does not exist", "other"),
                ("[WARN] Failed to create a temporary file", "other"),
                ("[", "other"),
                ("", "other"),
            })
            {
                var got = ParakeetTranscriptionService.NextStartStage(ParakeetTranscriptionService.StartStageNoOutput, line);
                Assert(got == stage, $"'{line}' maps to {got}, not {stage}");
                var after = ParakeetTranscriptionService.NextStartStage("cpu_ok", line);
                Assert(after == (stage == "other" ? "cpu_ok" : stage), $"'{line}' after cpu_ok maps to {after}");
            }

            string Group(string failure, int exitCode) =>
                string.Join("|", ParakeetTranscriptionService.StartFailureFingerprint(failure, exitCode));
            const string closed = ParakeetTranscriptionService.StartFailureStdoutClosed;
            Assert(Group(closed, -1073741819) != Group(closed, -1073741701), "two different crashes share one Sentry group");
            Assert(Group(closed, 5) == "parakeet-daemon-start-failed|stdout_closed|5", Group(closed, 5));
            Assert(Group(ParakeetTranscriptionService.StartFailureReadyTimeout, -1) == "parakeet-daemon-start-failed|ready_timeout",
                "a ready timeout lost its existing Sentry group");
        });

        run("Parakeet: a failed start reports the last step the engine logged (#3284)", () =>
        {
            foreach (var (name, lines, expected) in new[]
            {
                ("tokens", new[] { "[INFO] Engine: nemotron_ml", "[ERROR] Failed to initialize daemon: tokens.txt has 1025 lines" }, "args_parsed"),
                ("silent", Array.Empty<string>(), "no_output"),
                ("directml", new[] { "[INFO] Engine: nemo_transducer", "[INFO] Attempting DirectML provider...", "a driver's own line" }, "directml_attempt"),
                // The step must survive more than the 20 lines the tail keeps.
                ("noisy", new[] { "[INFO] CPU provider initialized successfully" }.Concat(Enumerable.Repeat("noise", 25)).ToArray(), "cpu_ok"),
            })
            {
                var marker = $"start-stage-{name}-{Guid.NewGuid():N}";
                var root = Path.Combine(Path.GetTempPath(), "HyperWhisper.SmokeTests", marker);
                var model = Path.Combine(root, marker);
                Directory.CreateDirectory(model);
                var service = new ParakeetTranscriptionService
                {
                    DaemonPathOverride = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    StartDaemonProcess = process =>
                    {
                        File.WriteAllLines(Path.Combine(root, "stderr.txt"), lines);
                        process.StartInfo.ArgumentList.Clear();
                        process.StartInfo.WorkingDirectory = root;
                        process.StartInfo.Arguments = "/d /q /c type stderr.txt 1>&2 & exit 5";
                        return process.Start();
                    },
                };
                try
                {
                    var failure = Task.Run(async () =>
                    {
                        try { await service.InitializeAsync(model, null); return null; }
                        catch (Exception ex) { return ex; }
                    }).GetAwaiter().GetResult();
                    Assert(failure is TranscriptionException, $"{name}: the start did not fail as a daemon failure: {failure?.GetType().Name ?? "no exception"}");

                    LoggingService.Flush();
                    var line = ReadLog().LastOrDefault(l => l.Contains($"parakeet_model_id={marker}", StringComparison.Ordinal))
                        ?? throw new InvalidOperationException($"{name}: the failure was not logged");
                    Assert(line.Contains($"parakeet_start_stage={expected},", StringComparison.Ordinal), $"{name}: expected {expected}, got: {line}");
                }
                finally
                {
                    service.DisposeModel();
                    try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
                }
            }
        });
    }

    private static IEnumerable<string> ReadLog()
    {
        foreach (var path in Directory.EnumerateFiles(AppPaths.LogsDirectory, "*.log"))
        {
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            while (reader.ReadLine() is { } line) yield return line;
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
