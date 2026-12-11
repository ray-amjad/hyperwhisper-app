// PARAKEET DAEMON LAUNCH PLAN
// The pure first half of starting the parakeet-engine daemon: the path guards, the
// engine picked from the model catalog, and the ProcessStartInfo (arguments, working
// directory, stdio encoding). Nothing here starts a process or touches the service's
// state; ParakeetTranscriptionService.InitializeCoreAsync spawns the daemon from it.

using System.Diagnostics;
using System.IO;
using System.Text;
using HyperWhisper.Models;

namespace HyperWhisper.Services;

internal static class ParakeetDaemonLaunchPlan
{
    /// <summary>The daemon binary and the Silero VAD model, both in the app directory.</summary>
    internal sealed record DaemonPaths(string DaemonPath, string VadModelPath);

    /// <summary>
    /// The engine the daemon loads for one model directory, from the model catalog.
    /// <see cref="ModelId"/> is the directory's leaf name, which is the catalog id.
    /// </summary>
    internal sealed record EngineSelection(string ModelId, string EngineArg, bool IsQwen3, bool IsOnline, bool IsCohere = false);

    /// <summary>
    /// What the service needs to start the daemon and to describe a failed start.
    /// <see cref="LoadedLanguage"/> is the language the spawn is recorded with (null
    /// becomes "auto"); <see cref="DaemonLanguage"/> is the <c>--language</c> value.
    /// </summary>
    internal sealed record LaunchSpec(
        ProcessStartInfo StartInfo,
        EngineSelection Engine,
        bool SupportsLanguageHint,
        string LoadedLanguage,
        string DaemonLanguage);

    /// <summary>
    /// Where Parakeet's DirectML session runs. <see cref="ProviderArg"/> is the daemon's
    /// <c>--provider</c> value and <see cref="DmlAdapterLuid"/> its <c>--dml-adapter-luid</c>
    /// (the daemon finds that adapter's index in its own DXGI order); null means the flag
    /// is not passed and the daemon keeps its default (DirectML on adapter 0, then CPU).
    /// <see cref="Reason"/> is for the log only.
    /// </summary>
    internal sealed record DeviceChoice(string? ProviderArg, long? DmlAdapterLuid, string Reason);

    /// <summary>
    /// The device rule (#1846). sherpa-onnx puts DirectML on DXGI adapter 0, which on most
    /// multi-GPU PCs is the integrated GPU: on an i7-8700 + UHD 630 + RTX 4060 box a warm
    /// 42 s clip took 9.5 s there, 3.3 s on the CPU and 1.7 s on the RTX 4060.
    /// <list type="bullet">
    /// <item>The best GPU is a discrete ML-class part (NVIDIA, AMD RX/PRO, Intel Arc) with a DXGI LUID: DirectML on it.</item>
    /// <item>The best GPU is Intel UHD/HD graphics (the class measured): CPU.</item>
    /// <item>Anything else (APUs, Iris, newer Intel iGPUs, unknown parts, a WMI-only GPU, no GPU info,
    /// ARM64, Qwen3, Nemotron, Cohere Transcribe): unchanged.</item>
    /// </list>
    /// </summary>
    internal static DeviceChoice ResolveDevice(GpuInfoService.GpuInfo? bestGpu, EngineSelection engine, bool isX64)
    {
        if (!isX64 || engine.IsQwen3 || engine.IsOnline || engine.IsCohere)
        {
            return new DeviceChoice(null, null, "engine default");
        }

        if (bestGpu == null)
        {
            return new DeviceChoice(null, null, "no GPU info");
        }

        if (bestGpu.IsDiscreteForMl)
        {
            return bestGpu.AdapterLuid is long luid
                ? new DeviceChoice(null, luid, $"discrete GPU {bestGpu.Name}")
                : new DeviceChoice(null, null, $"discrete GPU {bestGpu.Name} has no DXGI LUID (WMI fallback)");
        }

        if (GpuInfoService.IsIntelUhdOrHdGraphicsName(bestGpu.Name))
        {
            return new DeviceChoice("cpu", null, $"integrated GPU only ({bestGpu.Name})");
        }

        return new DeviceChoice(null, null, $"best GPU {bestGpu.Name} kept on the default");
    }

    /// <summary>
    /// Resolves the absolute path to the parakeet-engine.exe daemon binary.
    /// </summary>
    private static string GetDaemonPath()
    {
        var appDir = AppDomain.CurrentDomain.BaseDirectory;
        return Path.Combine(appDir, "parakeet-engine", "parakeet-engine.exe");
    }

    /// <summary>
    /// Resolves the absolute path to the Silero VAD ONNX model used by the daemon.
    /// </summary>
    private static string GetVadModelPath()
    {
        var appDir = AppDomain.CurrentDomain.BaseDirectory;
        return Path.Combine(appDir, "parakeet-engine", "silero_vad.onnx");
    }

    /// <summary>
    /// The path guards, in their order: a missing daemon binary throws
    /// <see cref="TranscriptionErrorCode.DaemonStartFailed"/>, a missing model directory
    /// <see cref="TranscriptionErrorCode.OnnxModelFileMissing"/>; a missing VAD model is
    /// only logged, and the daemon runs without VAD.
    /// </summary>
    internal static DaemonPaths ValidatePaths(string modelDirectory, string? daemonPathOverride = null)
    {
        var daemonPath = daemonPathOverride ?? GetDaemonPath();
        var vadModelPath = GetVadModelPath();

        // Guard: validate daemon binary exists
        if (!File.Exists(daemonPath))
        {
            LoggingService.Error("ParakeetTranscriptionService: Daemon binary not found in the app directory");
            throw new TranscriptionException(
                TranscriptionErrorCode.DaemonStartFailed,
                // The path is out of the message too, not just the log line: this
                // message travels one frame up and is logged again as ex.Message by
                // TranscriptionRetryHandler and MainViewModel. GetUserMessage() is a
                // fixed sentence for this code, so nothing the user sees changes.
                "Parakeet engine binary not found in the app directory",
                "Parakeet");
        }

        // Guard: validate model directory exists
        if (!Directory.Exists(modelDirectory))
        {
            LoggingService.Error("ParakeetTranscriptionService: Model directory not found");
            throw new TranscriptionException(
                TranscriptionErrorCode.OnnxModelFileMissing,
                // Same reason as above - GetUserMessage() covers this code too.
                "Model directory not found",
                "Parakeet");
        }

        // Guard: validate VAD model exists
        if (!File.Exists(vadModelPath))
        {
            LoggingService.Warn("ParakeetTranscriptionService: VAD model not found in the app directory, proceeding without VAD");
        }

        return new DaemonPaths(daemonPath, vadModelPath);
    }

    /// <summary>
    /// The engine for <paramref name="modelDirectory"/>. A pure catalog lookup: the
    /// service stores <see cref="EngineSelection.IsQwen3"/> and
    /// <see cref="EngineSelection.IsOnline"/> before it calls <see cref="Build"/>.
    /// </summary>
    internal static EngineSelection ResolveEngine(string modelDirectory)
    {
        // Resolve which engine the daemon should load from the model catalog
        // (the model directory's leaf name is the model Id). Falls back to the
        // Parakeet transducer for anything not in the catalog.
        var modelId = Path.GetFileName(modelDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var modelInfo = ParakeetModelInfo.AllModels.FirstOrDefault(m => m.Id == modelId);
        var engineArg = modelInfo?.DaemonEngineArg ?? "nemo_transducer";
        return new EngineSelection(
            modelId,
            engineArg,
            IsQwen3: modelInfo?.Engine == ParakeetEngine.Qwen3,
            IsOnline: modelInfo?.Engine == ParakeetEngine.NemotronMl,
            IsCohere: modelInfo?.Engine == ParakeetEngine.CohereTranscribe);
    }

    /// <summary>
    /// The daemon's <see cref="ProcessStartInfo"/>: its arguments, working directory
    /// and stdio encoding, and the language the spawn is recorded with.
    /// </summary>
    internal static LaunchSpec Build(
        DaemonPaths paths,
        string modelDirectory,
        string? language,
        EngineSelection engine,
        DeviceChoice device)
    {
        var engineArg = engine.EngineArg;
        LoggingService.Info($"  Engine: {engineArg}");

        // The caller passes null for "auto-detect" (MainViewModel converts the
        // "auto" UI value to null). Qwen3 and Nemotron have real auto language
        // handling, so forward "auto" instead of defaulting those engines to English.
        // Cohere has none: the daemon itself maps "auto" to English.
        var supportsLanguageHint = engine.IsOnline || engine.IsQwen3 || engine.IsCohere;
        var loadedLanguage = language ?? "auto";
        var daemonLanguage = supportsLanguageHint ? loadedLanguage : "auto";
        if (supportsLanguageHint)
        {
            LoggingService.Info($"  Language: {daemonLanguage}");
        }
        else
        {
            LoggingService.Info($"  Requested language '{loadedLanguage}' is auto-detected by Parakeet TDT (not applied)");
        }

        var startInfo = CreateStartInfo(paths.DaemonPath);

        // Build arguments via ArgumentList so .NET applies correct Windows
        // quoting/escaping. String concatenation corrupts paths containing a
        // quote or a trailing backslash (e.g. a UNC path like \\server\share\),
        // where CommandLineToArgvW treats the trailing \" as an escaped quote.
        startInfo.ArgumentList.Add("--model");
        startInfo.ArgumentList.Add(modelDirectory);
        if (supportsLanguageHint)
        {
            startInfo.ArgumentList.Add("--language");
            startInfo.ArgumentList.Add(daemonLanguage);
        }
        else if (!string.IsNullOrWhiteSpace(language))
        {
            // Read only by a daemon older than --segment-join below: the
            // committed x64 parakeet-engine.exe predates it, and skips an
            // unknown flag and its value. Drop it once that exe is rebuilt.
            startInfo.ArgumentList.Add("--join-language");
            startInfo.ArgumentList.Add(language);
        }
        // The host, not the daemon, decides the segment join (#902). Nothing is
        // sent for auto: the daemon resolves an auto join itself.
        var segmentJoin = ParakeetTranscriptionService.ResolveSegmentJoinArgument(language);
        if (segmentJoin != null)
        {
            startInfo.ArgumentList.Add("--segment-join");
            startInfo.ArgumentList.Add(segmentJoin);
        }
        startInfo.ArgumentList.Add("--vad-model");
        startInfo.ArgumentList.Add(paths.VadModelPath);
        startInfo.ArgumentList.Add("--engine");
        startInfo.ArgumentList.Add(engineArg);

        if (device.ProviderArg != null)
        {
            startInfo.ArgumentList.Add("--provider");
            startInfo.ArgumentList.Add(device.ProviderArg);
        }
        if (device.DmlAdapterLuid is long luid)
        {
            startInfo.ArgumentList.Add("--dml-adapter-luid");
            startInfo.ArgumentList.Add(luid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        LoggingService.Info(
            $"  Parakeet device: provider={device.ProviderArg ?? "default"}, " +
            $"dml_adapter={(device.DmlAdapterLuid is long l ? $"luid 0x{l:X}" : "default")}, " +
            $"reason={device.Reason}");

        // The argument SHAPE, not the command line. ArgumentList holds the model
        // directory and the VAD model path, both under the user's profile, so
        // joining it printed their Windows account name into the log file. The
        // engine, the language hint and the argument count are what a failed
        // start actually needs.
        LoggingService.Debug(
            $"ParakeetTranscriptionService: Starting daemon (engine={engineArg}, " +
            $"language_hint={(supportsLanguageHint ? daemonLanguage : "n/a")}, " +
            $"join_language={(!supportsLanguageHint && !string.IsNullOrWhiteSpace(language) ? language : "n/a")}, " +
            $"segment_join={segmentJoin ?? "n/a"}, " +
            $"arg_count={startInfo.ArgumentList.Count})");

        return new LaunchSpec(startInfo, engine, supportsLanguageHint, loadedLanguage, daemonLanguage);
    }

    /// <summary>
    /// The daemon's process shape, without arguments: its working directory and its
    /// redirected, UTF-8 stdio.
    /// </summary>
    private static ProcessStartInfo CreateStartInfo(string daemonPath)
    {
        return new ProcessStartInfo
        {
            FileName = daemonPath,
            // Pin the daemon's working directory to its own folder. The child inherits
            // HyperWhisper.exe's CWD by default (often C:\Users\<user> when launched from
            // the Start Menu), and the Windows DLL search order probes the CWD before %PATH%.
            // Pinning it to the engine folder — where the legit ONNX Runtime / DirectML
            // native DLLs are installed — prevents DLL planting from a user-writable CWD.
            WorkingDirectory = Path.GetDirectoryName(daemonPath)!,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // The daemon speaks raw UTF-8 on stdin/stdout (it puts both in _O_BINARY and
            // passes non-ASCII bytes through unescaped). Without these, redirected-stream
            // encoding defaults to the console code page — a legacy ANSI/OEM page on most
            // non-US Windows locales — which mojibakes accented/Cyrillic/Greek/CJK output
            // from multilingual Parakeet. UTF8Encoding(false) suppresses the BOM so the
            // stdin writer never prepends EF BB BF to the first JSON request line.
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            CreateNoWindow = true
        };
    }
}
