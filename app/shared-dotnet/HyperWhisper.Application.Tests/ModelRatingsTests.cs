using System.Text.RegularExpressions;
using HyperWhisper.ModelManagement;
using HyperWhisper.ModelReadiness;
using HyperWhisper.PortableApplication;

// The Model Library's Speed / Accuracy bars come from one measured benchmark run. Pins a few
// measured values, checks every Linux library row has a rating (an explicit table entry, not
// the (3,3) fallback), that every "not measured" id still carries bars, and that the Windows
// head's private copy of the tables (ModelLibraryManager.cs) matches this shared one.
static class ModelRatingsTests
{
    // Library rows with no rating anywhere and no benchmark row: they fall back to the
    // documented default. Listed so a NEW unrated row fails this test.
    private static readonly HashSet<string> KnownUnrated = new(StringComparer.Ordinal)
    {
        "gemini-3.5-transcribe-live", // Linux live row; no measurement
        "grok-4.7",                   // BYOK text row added 2026-12; no measurement yet
        "gpt-6.1-terra",              // BYOK text row added 2026-12; no measurement yet
    };

    // Rows only the Linux head draws, so only the shared table carries them.
    private static readonly HashSet<string> SharedOnlyCloud = new(StringComparer.Ordinal)
    {
        "default", "scribe_v2_realtime",
    };

    public static void Run()
    {
        PinnedValues();
        EveryLibraryRowHasARating();
        NotMeasuredRowsKeepBars();
        WindowsTablesMatchShared();
        Console.WriteLine("Model ratings tests passed.");
    }

    private static void PinnedValues()
    {
        Check(ModelRatings.Whisper["large-v3"] == new ModelRating(2, 5), "whisper large-v3");
        Check(ModelRatings.Whisper["large-v3-turbo"] == new ModelRating(2, 3), "whisper large-v3-turbo");
        Check(ModelRatings.Parakeet["parakeet-v3"] == new ModelRating(5, 4), "parakeet-v3");
        Check(ModelRatings.Parakeet["nemotron-3.5-ml-560ms"] == new ModelRating(5, 1), "nemotron streaming");
        Check(ModelRatings.Cloud["chirp_3"] == new ModelRating(2, 4), "chirp_3");
        Check(ModelRatings.Cloud["muse-voice-transcribe-1.0"] == new ModelRating(3, 4), "muse");
        Check(ModelRatings.PostProcessing["gpt-oss-120b"] == new ModelRating(5, 1), "cerebras gpt-oss-120b");

        // Local Gemma rows: measured ones show the measured bars, unmeasured keep the flat bars.
        var e2b = PortableModelCatalog.LocalLlm.Single(model => model.Id == "gemma-4-E2B-it-Q4_K_M.gguf");
        var g12 = PortableModelCatalog.LocalLlm.Single(model => model.Id == "gemma-4-12b-it-Q4_K_M.gguf");
        Check(ModelRatings.For(LocalText(e2b.Id), e2b) == new ModelRating(4, 1), "gemma E2B row");
        Check(ModelRatings.For(LocalText(g12.Id), g12) == new ModelRating(3, 3), "gemma 12B row keeps flat bars");
    }

    private static void EveryLibraryRowHasARating()
    {
        var missing = new List<string>();
        foreach (var capability in UnifiedModelCatalog.LoadBundled())
        {
            if (capability.Surface == ModelSurface.CustomEndpoint) continue;
            var table = capability.Workload == ModelWorkload.Text
                ? ModelRatings.PostProcessing
                : capability.Deployment == ModelDeployment.Local
                    ? (capability.ProviderId.StartsWith("parakeet", StringComparison.OrdinalIgnoreCase)
                        || capability.ProviderId.StartsWith("nemotron", StringComparison.OrdinalIgnoreCase)
                        ? ModelRatings.Parakeet
                        : ModelRatings.Whisper)
                    : ModelRatings.Cloud;
            if (!table.ContainsKey(capability.ModelId) && !KnownUnrated.Contains(capability.ModelId)
                && !(table == ModelRatings.Cloud && ModelRatings.CloudNotYetRated.Contains(capability.ModelId)))
                missing.Add($"{capability.Key} ({capability.ModelId})");
        }
        Check(missing.Count == 0, "library rows with no rating: " + string.Join(", ", missing));
    }

    private static void NotMeasuredRowsKeepBars()
    {
        foreach (var id in ModelRatings.PostProcessingNotMeasured)
            Check(ModelRatings.PostProcessing.ContainsKey(id), $"{id} is marked not measured but has no bars");
        foreach (var id in ModelRatings.CloudSpeedNotMeasured)
            Check(ModelRatings.Cloud.ContainsKey(id), $"{id} is marked not measured but has no bars");
        // A not-yet-rated row carries no copied rating, and the rows the 15 Dec 2026 lineup
        // review removed carry none either.
        foreach (var id in ModelRatings.CloudNotYetRated)
            Check(!ModelRatings.Cloud.ContainsKey(id), $"{id} is not yet rated but has bars");
        foreach (var id in new[] { "universal-3-5-pro", "universal-3-5-pro-medical", "nova-2-general", "nova-2-medical",
                     "mai-transcribe-1.5", "voxtral-mini-latest", "scribe_v1",
                     // #3216 (OpenAI + Gemini speech rows).
                     "whisper-1", "gpt-4o-transcribe", "gpt-4o-mini-transcribe", "gpt-4o-mini-transcribe-2025-12-15",
                     "gemini-2.5-flash-lite", "gemini-3.1-flash-lite", "gemini-3.6-flash", "gemini-3.1-pro-preview",
                     "gemini-3.5-transcribe" })
            Check(!ModelRatings.Cloud.ContainsKey(id), $"{id} left the lineup but still has bars");
    }

    private static void WindowsTablesMatchShared()
    {
        var source = File.ReadAllText(RepoFile("app", "windows", "HyperWhisper", "Services", "ModelLibraryManager.cs"));
        Compare(source, "CloudRatings", ModelRatings.Cloud, SharedOnlyCloud);
        Compare(source, "WhisperRatings", ModelRatings.Whisper, new HashSet<string>());
        Compare(source, "ParakeetRatings", ModelRatings.Parakeet, new HashSet<string>());
        Compare(source, "PostProcessingRatings", ModelRatings.PostProcessing, new HashSet<string>());

        var notMeasured = Regex.Match(source, @"PostProcessingNotMeasured = new\(StringComparer\.Ordinal\)\s*\{(?<body>.*?)\};",
            RegexOptions.Singleline);
        Check(notMeasured.Success, "Windows PostProcessingNotMeasured not found");
        var windowsIds = Regex.Matches(notMeasured.Groups["body"].Value, "\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToHashSet();
        Check(windowsIds.SetEquals(ModelRatings.PostProcessingNotMeasured), "Windows and shared not-measured sets differ");
    }

    private static void Compare(string source, string name, IReadOnlyDictionary<string, ModelRating> shared, IReadOnlySet<string> sharedOnly)
    {
        var block = Regex.Match(source, name + @" = new\(\)\s*\{(?<body>.*?)\n    \};", RegexOptions.Singleline);
        Check(block.Success, $"Windows {name} not found");
        var windows = Regex.Matches(block.Groups["body"].Value, @"\[""(?<id>[^""]+)""\]\s*=\s*\((?<s>\d), (?<a>\d)\)")
            .ToDictionary(m => m.Groups["id"].Value, m => new ModelRating(int.Parse(m.Groups["s"].Value), int.Parse(m.Groups["a"].Value)));
        Check(windows.Count > 0, $"Windows {name} parsed empty");
        foreach (var (id, rating) in shared)
        {
            if (sharedOnly.Contains(id)) continue;
            Check(windows.TryGetValue(id, out var w), $"Windows {name} lacks {id}");
            Check(w == rating, $"Windows {name}[{id}] = {w}, shared = {rating}");
        }
        foreach (var id in windows.Keys)
            Check(shared.ContainsKey(id), $"shared {name} lacks Windows id {id}");
    }

    private static ModelCapability LocalText(string id) => new(
        $"local/{id}", id, "localLLM", id, ModelDeployment.Local, ModelWorkload.Text,
        ModelSurface.PostProcessing, false, true, [], false);

    private static string RepoFile(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "shared-conformance")))
            directory = directory.Parent;
        Check(directory is not null, "repository root was not found above the test output");
        return Path.Combine([directory!.FullName, .. parts]);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
