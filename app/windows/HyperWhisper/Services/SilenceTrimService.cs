// SILENCE TRIM SERVICE
// Windows half of "Remove silence before transcription" (macOS VADProcessingService).
//
// The decision and the trim live in HyperWhisper.Application
// (SilenceTrimBeforeTranscription + PortableWaveVoiceActivityTrimmer), where the portable
// tests cover them. This wrapper reads the setting, loads the detector, moves the work off the
// dispatcher, owns the scratch folder and logs.
//
// Detector: Silero (HyperWhisper.SileroVad, the detector Linux uses), on the silero_vad.onnx
// and onnxruntime.dll the app already ships in its parakeet-engine folder; macOS uses Silero
// too. When either cannot load, nothing is trimmed and the original is transcribed: there is
// deliberately no energy-detector fallback, which can cut quiet speech.
//
// The trimmed WAV is a scratch file: written to %LOCALAPPDATA%\HyperWhisper\Temp\vad and sent to
// the provider. When the transcription ends the caller keeps it on the History row
// (KeepTrimmedCopy), so the page can play it, or deletes it (DeleteTrimmedCopy). Copies a crash
// left behind are swept on the first trim of the next run.
//
// Runs for batch recordings, file imports and History retries only. Streaming sessions are
// never trimmed, as on macOS.

using System.IO;
using System.Runtime.InteropServices;
using HyperWhisper.PortableApplication.Audio;
using HyperWhisper.SileroVad;
using Microsoft.ML.OnnxRuntime;

namespace HyperWhisper.Services;

public static class SilenceTrimService
{
    private static readonly object NativeGate = new();
    private static bool _nativeResolverSet;
    private static int _swept;

    /// <summary>Where trimmed scratch copies are written; app-owned, and nothing else is kept there.</summary>
    internal static string ScratchDirectory => AppPaths.Combine("Temp", "vad");

    /// <summary>
    /// Trims <paramref name="audioPath"/> when the setting is on and the audio qualifies. Never
    /// throws (a cancelled token returns the original; the caller checks the token after). A
    /// trimmed copy is a scratch file in <see cref="ScratchDirectory"/>: the caller transcribes
    /// <see cref="SilenceTrimOutcome.TranscriptionPath"/> and passes the outcome to
    /// <see cref="KeepTrimmedCopy"/> or <see cref="DeleteTrimmedCopy"/> in a finally.
    /// </summary>
    /// <param name="context">Call-site label for the log ("Recording", "FileImport", "Retry").</param>
    /// <param name="enabled">The setting; null reads <see cref="SettingsService.EnableVAD"/>.</param>
    public static async Task<SilenceTrimOutcome> TrimForTranscriptionAsync(
        string audioPath,
        double durationSeconds,
        string context,
        CancellationToken cancellationToken,
        bool? enabled = null)
    {
        var isEnabled = enabled ?? SettingsService.Instance.EnableVAD;
        SilenceTrimOutcome Original(string reason) => new(audioPath, null, durationSeconds, durationSeconds, reason);
        if (!isEnabled) return Original("vad.disabled");
        // The common case (short dictations): decided without leaving the calling thread.
        if (durationSeconds < SilenceTrimBeforeTranscription.MinimumDurationSeconds) return Original("vad.short_audio");

        SilenceTrimOutcome outcome;
        try
        {
            // Off the dispatcher: the model load and the trimmer's two passes over the file.
            outcome = await Task.Run(() => TrimAsync(audioPath, durationSeconds, cancellationToken), CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"[{context}] VAD: trim failed, using the original audio: {ex.Message}");
            return Original("vad.failed");
        }

        if (outcome.WasTrimmed)
        {
            LoggingService.Info($"[{context}] VAD trimmed {outcome.SilenceRemovedSeconds:F1}s of silence " +
                $"(original: {outcome.OriginalDurationSeconds:F1}s -> trimmed: {outcome.TranscriptionDurationSeconds:F1}s)");
        }
        else
        {
            LoggingService.Info($"[{context}] VAD kept the original audio ({outcome.Reason}, {durationSeconds:F1}s)");
        }
        return outcome;
    }

    /// <summary>
    /// Keeps the trimmed copy on a History row once its transcription has ended and the row says
    /// how, as macOS does. Returns at once; the file is compressed (when recordings are) and
    /// moved in the background. A row that is gone takes the copy with it. A no-op when nothing
    /// was trimmed. Never throws.
    /// </summary>
    public static void KeepTrimmedCopy(Guid? transcriptId, SilenceTrimOutcome? outcome)
    {
        if (outcome?.TrimmedAudioPath is not { } path) return;
        if (transcriptId is not { } id)
        {
            DeleteTrimmedCopy(outcome);
            return;
        }

        // The compression must not delay the text. SaveTrimmedCopy logs its own failures.
        // ast-grep-ignore: no-discarded-task-run -- SaveTrimmedCopy catches and logs everything.
        _ = Task.Run(() => HistoryService.Instance.SaveTrimmedCopy(id, path, StorageService.Instance.TryConvertWavToM4A));
    }

    /// <summary>
    /// Deletes the trimmed scratch copy of a transcription that ended without a row to keep it
    /// on, or whose row must stay as it was. A no-op when nothing was trimmed. Never throws.
    /// </summary>
    public static void DeleteTrimmedCopy(SilenceTrimOutcome? outcome)
    {
        if (!SilenceTrimBeforeTranscription.DeleteTrimmedCopy(outcome))
        {
            LoggingService.Warn("VAD: could not delete a trimmed scratch copy; the next run's sweep removes it");
        }
    }

    private static async Task<SilenceTrimOutcome> TrimAsync(string audioPath, double durationSeconds, CancellationToken cancellationToken)
    {
        SweepLeftoversOnce();
        // One session per trim: Silero is stateful, and a dictation can be trimmed while a
        // History retry is. Loading the 0.6 MB model costs milliseconds against 30 s or more of audio.
        using var detector = TryCreateDetector();
        if (detector is null)
        {
            return new SilenceTrimOutcome(audioPath, null, durationSeconds, durationSeconds, "vad.detector_unavailable");
        }
        var trimmer = SilenceTrimBeforeTranscription.Create(detector);
        return await trimmer.RunAsync(audioPath, durationSeconds, enabled: true, ScratchDirectory, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The Silero detector on the engine folder's model and ONNX Runtime, or null when either is
    /// missing or does not load.
    /// </summary>
    private static SileroVoiceActivityDetector? TryCreateDetector()
    {
        var modelPath = ParakeetDaemonLaunchPlan.GetVadModelPath();
        var runtimePath = Path.Combine(Path.GetDirectoryName(modelPath)!, "onnxruntime.dll");
        if (!File.Exists(modelPath) || !File.Exists(runtimePath))
        {
            LoggingService.Warn("VAD: the Silero model or ONNX Runtime is missing from the parakeet-engine folder; not trimming");
            return null;
        }
        try
        {
            UseEngineOnnxRuntime(runtimePath);
            return new SileroVoiceActivityDetector(new OnnxSileroInferenceSession(modelPath));
        }
        catch (Exception ex)
        {
            // DllNotFoundException, TypeInitializationException (an incompatible runtime),
            // OnnxRuntimeException, InvalidDataException (unexpected tensor contract), ...
            LoggingService.Warn($"VAD: the Silero detector did not load ({ex.GetType().Name}: {ex.Message}); not trimming");
            return null;
        }
    }

    /// <summary>
    /// Points the managed ONNX Runtime binding at the onnxruntime.dll in the parakeet-engine
    /// folder, by absolute path, instead of the default probe (next to HyperWhisper.exe, where
    /// none is shipped, then the DLL search path).
    /// </summary>
    private static void UseEngineOnnxRuntime(string runtimePath)
    {
        lock (NativeGate)
        {
            if (_nativeResolverSet) return;
            NativeLibrary.SetDllImportResolver(typeof(InferenceSession).Assembly, (name, _, _) =>
                string.Equals(name, "onnxruntime", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "onnxruntime.dll", StringComparison.OrdinalIgnoreCase)
                    ? NativeLibrary.Load(runtimePath)
                    : IntPtr.Zero);
            _nativeResolverSet = true;
        }
    }

    /// <summary>
    /// Deletes scratch copies an earlier run left behind (a crash mid-transcription). Only files
    /// last written before this process started, so a copy this run is using is never touched.
    /// </summary>
    private static void SweepLeftoversOnce()
    {
        if (Interlocked.Exchange(ref _swept, 1) == 1) return;
        try
        {
            var directory = ScratchDirectory;
            if (!Directory.Exists(directory)) return;
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var started = process.StartTime.ToUniversalTime();
            foreach (var file in Directory.EnumerateFiles(directory, "vad-*"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < started) File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    LoggingService.Debug($"VAD: could not sweep a leftover scratch copy: {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            LoggingService.Debug($"VAD: scratch sweep failed: {ex.Message}");
        }
    }
}
