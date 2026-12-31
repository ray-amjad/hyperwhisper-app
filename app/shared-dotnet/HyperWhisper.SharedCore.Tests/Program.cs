using System.Net;
using System.Text;
using System.Text.Json;
using HyperWhisper.SharedCore;

var tests = new (string Name, Func<Task> Run)[]
{
    ("CJK detection crosses the Linux UniFFI boundary", () =>
    {
        Assert.False(SharedCoreBridge.ContainsCjk("HyperWhisper"));
        Assert.True(SharedCoreBridge.ContainsCjk("音声"));
        return Task.CompletedTask;
    }),
    ("the Cloud connection is opened early, once a minute, without a key", CloudWarmUpTests.RunAsync),
    ("application types normalize through the shared catalog", () =>
    {
        Assert.Equal("terminal", SharedCoreBridge.NormalizeAppType("Terminal"));
        return Task.CompletedTask;
    }),
    ("language-aware spacing stays in the shared core", () =>
    {
        Assert.Equal("hello ", SharedCoreBridge.AppendTrailingSpace("hello", "en"));
        return Task.CompletedTask;
    }),
    // The CJK segment-join policy (issue #286). The parakeet daemon and the
    // Linux live-delivery path both pick their separator from this instead of
    // keeping a private ja|zh|ko|yue table.
    ("the no-space join policy stays in the shared core", () =>
    {
        foreach (var code in new[] { "ja", "zh", "ko", "yue", "th", "zh-Hant" })
        {
            Assert.True(SharedCoreBridge.IsNoSpaceLanguage(code));
        }
        // Case-insensitive, whitespace-tolerant, two-character prefix fallback.
        Assert.True(SharedCoreBridge.IsNoSpaceLanguage("JA"));
        Assert.True(SharedCoreBridge.IsNoSpaceLanguage("zh-CN"));
        Assert.True(SharedCoreBridge.IsNoSpaceLanguage("  ja  "));
        // "No language declared" is not a no-space language — text-based
        // detection is ContainsCjk's job, not this one's.
        foreach (var code in new[] { "en", "de", "en-US", "auto", "" })
        {
            Assert.False(SharedCoreBridge.IsNoSpaceLanguage(code));
        }
        Assert.False(SharedCoreBridge.IsNoSpaceLanguage(null));
        return Task.CompletedTask;
    }),
    // The auto-language hole. "auto" is the DEFAULT streaming language and what
    // the hosts send the daemon for a mode with no language, so a policy read
    // from the language alone would leave #286 unfixed for almost every user.
    ("the segment separator falls back to the text when no language is declared", () =>
    {
        // A declared language decides on its own, whatever the text looks like.
        Assert.Equal("", SharedCoreBridge.SegmentSeparator("ja", "hello", "world"));
        Assert.Equal("", SharedCoreBridge.SegmentSeparator("ZH-CN", "hello", "world"));
        Assert.Equal(" ", SharedCoreBridge.SegmentSeparator("en", "こんにちは", "世界"));

        // With nothing declared, the text decides — this is the case the fix
        // exists for: default settings, Japanese dictation.
        foreach (var automatic in new string?[] { null, "", "   ", "auto", "AUTO", " Auto " })
        {
            Assert.True(SharedCoreBridge.IsAutomaticLanguage(automatic));
            Assert.Equal("", SharedCoreBridge.SegmentSeparator(automatic, "こんにちは", "世界"));
            Assert.Equal(" ", SharedCoreBridge.SegmentSeparator(automatic, "hello", "world"));
        }
        Assert.False(SharedCoreBridge.IsAutomaticLanguage("en"));
        Assert.False(SharedCoreBridge.IsAutomaticLanguage("ja"));

        // EITHER side of the boundary being continuous-script joins without a
        // space. The accumulated text is the primary signal, because a single
        // segment often carries no script evidence at all: these four all used to
        // wedge a space into the middle of a Japanese dictation.
        Assert.Equal("", SharedCoreBridge.SegmentSeparator("auto", "こんにちは", ""));
        Assert.Equal("", SharedCoreBridge.SegmentSeparator("auto", "こんにちは", null));
        Assert.Equal("", SharedCoreBridge.SegmentSeparator("auto", "日本語", "。"));
        Assert.Equal("", SharedCoreBridge.SegmentSeparator("auto", "これは", "2024年"));
        Assert.Equal("", SharedCoreBridge.SegmentSeparator("auto", "これは", "OK"));
        Assert.Equal("", SharedCoreBridge.SegmentSeparator("auto", "これはOK", "です"));
        // The first boundary of a stream has no accumulated text, so the incoming
        // segment still has to be able to decide it.
        Assert.Equal("", SharedCoreBridge.SegmentSeparator("auto", "", "世界"));
        Assert.Equal("", SharedCoreBridge.SegmentSeparator("auto", null, "世界"));
        // Nothing on either side is not evidence of a no-space language.
        Assert.Equal(" ", SharedCoreBridge.SegmentSeparator("auto", "", ""));
        Assert.Equal(" ", SharedCoreBridge.SegmentSeparator("auto", null, null));

        // Thai is a no-space LANGUAGE but is not CJK, so the auto fallback has to
        // detect it too or `th` and `auto` disagree on the same audio.
        Assert.True(SharedCoreBridge.IsNoSpaceLanguage("th"));
        Assert.True(SharedCoreBridge.IsContinuousScript("สวัสดี"));
        Assert.False(SharedCoreBridge.ContainsCjk("สวัสดี"));
        Assert.Equal("", SharedCoreBridge.SegmentSeparator("th", "สวัสดี", "ครับ"));
        Assert.Equal("", SharedCoreBridge.SegmentSeparator("auto", "สวัสดี", "ครับ"));

        // End to end, through the production join: the three-segment Japanese
        // dictation from issue #286 on the default "auto" language. Both sinks
        // build from these separators, so asserting the join asserts the typed
        // text and the saved text at once.
        Assert.Equal("こんにちは世界です", SharedCoreBridge.JoinSegments("auto", ["こんにちは", "世界", "です"]));
        Assert.Equal("hello there world", SharedCoreBridge.JoinSegments("auto", ["hello", "there", "world"]));
        // A segment that decoded to nothing is skipped, not separated.
        Assert.Equal("こんにちは世界", SharedCoreBridge.JoinSegments("auto", ["こんにちは", "", "世界"]));
        Assert.Equal("hello world", SharedCoreBridge.JoinSegments("auto", ["hello", "   ", "world"]));
        Assert.Equal("สวัสดีครับ", SharedCoreBridge.JoinSegments("auto", ["สวัสดี", "ครับ"]));
        // Where the boundaries fell must not change the result — that is what
        // keeps the daemon and the host in agreement when their VAD differs.
        Assert.Equal("これはtestです", SharedCoreBridge.JoinSegments("auto", ["これはtestです"]));
        Assert.Equal("これはtestです", SharedCoreBridge.JoinSegments("auto", ["これは", "test", "です"]));
        Assert.Equal("これはtestです", SharedCoreBridge.JoinSegments("auto", ["これ", "はtest", "です"]));
        return Task.CompletedTask;
    }),
    ("backup validation returns structured failures", () =>
    {
        Assert.True(SharedCoreBridge.ValidateBackup("{}").Count > 0);
        return Task.CompletedTask;
    }),
    ("post-processing prompts use shared Rust presets and dynamic context", () =>
    {
        var prompt = SharedCoreBridge.BuildPostProcessingPrompt(new PortablePromptContext(
            "hyper", "", "british", "English", "Keep names exact.", ["HyperWhisper"],
            true, true, false, "12:00", "UTC", "en-GB", "test-host"));
        Assert.True(prompt.SystemPrompt.Contains("<USER_SYSTEM_PROMPT>", StringComparison.Ordinal));
        Assert.True(prompt.SystemPrompt.Contains("Keep names exact.", StringComparison.Ordinal));
        Assert.True(prompt.SystemInfo.Contains("HyperWhisper", StringComparison.Ordinal));
        Assert.True(prompt.SystemInfo.Contains("test-host", StringComparison.Ordinal));
        return Task.CompletedTask;
    }),
    ("application and OCR context reaches the shared Rust prompt", () =>
    {
        var withoutContext = Prompt();
        var withContext = Prompt(
            AppType: "browser",
            AppName: "Firefox",
            Category: "browser",
            Description: "Compose message",
            TextFormat: "plain text",
            BrowserHost: "example.test",
            BrowserTabTitle: "Inbox",
            FocusedElement: "text area",
            FocusedContent: "Hello team",
            ScreenOcrText: "Visible screen text",
            AppTypeConfidence: "high",
            AppTypeSource: "desktop",
            HasApplicationContext: true);

        Assert.Equal(withoutContext.SystemPrompt, withContext.SystemPrompt);
        Assert.False(withoutContext.SystemInfo.Contains("<APPLICATION_CONTEXT>", StringComparison.Ordinal));
        Assert.True(withContext.SystemInfo.Contains("<APPLICATION_CONTEXT>", StringComparison.Ordinal));
        foreach (var expected in new[] { "Firefox", "browser", "Compose message", "plain text", "example.test", "Inbox", "text area", "Visible screen text", "high", "desktop" })
            Assert.True(withContext.SystemInfo.Contains(expected, StringComparison.Ordinal));
        return Task.CompletedTask;
    }),
    ("application prompt privacy bounds match desktop capture limits", () =>
    {
        var focused = new string('F', 100) + "FOCUSED_SECRET";
        var ocr = new string('O', 2000) + "OCR_SECRET";
        var boundedFocus = Prompt(
            AppType: "editor",
            AppName: "Editor",
            FocusedContent: focused,
            HasApplicationContext: true);
        var boundedOcr = Prompt(
            AppType: "editor",
            AppName: "Editor",
            ScreenOcrText: ocr,
            HasApplicationContext: true);

        Assert.DoesNotContain("FOCUSED_SECRET", boundedFocus.SystemInfo);
        Assert.True(boundedFocus.SystemInfo.Contains(new string('F', 100) + "...", StringComparison.Ordinal));
        Assert.DoesNotContain("OCR_SECRET", boundedOcr.SystemInfo);
        Assert.True(boundedOcr.SystemInfo.Contains(new string('O', 2000), StringComparison.Ordinal));
        return Task.CompletedTask;
    }),
    ("context fields are inert when context is absent", () =>
    {
        var baseline = Prompt();
        var disabled = Prompt(
            AppType: "browser",
            AppName: "must-not-appear",
            FocusedContent: "must-not-appear",
            ScreenOcrText: "must-not-appear",
            HasApplicationContext: false);
        Assert.Equal(baseline.SystemPrompt, disabled.SystemPrompt);
        Assert.Equal(baseline.SystemInfo, disabled.SystemInfo);
        return Task.CompletedTask;
    }),
    ("OCR-only snapshots produce application context without an app name", () =>
    {
        var prompt = Prompt(
            ScreenOcrText: "OCR-only visible text",
            HasApplicationContext: true);
        Assert.True(prompt.SystemInfo.Contains("<APPLICATION_CONTEXT>", StringComparison.Ordinal));
        Assert.True(prompt.SystemInfo.Contains("OCR-only visible text", StringComparison.Ordinal));
        return Task.CompletedTask;
    }),
    ("cloud catalog enumerates every batch provider", () =>
    {
        var providers = CloudTranscriptionService.Providers;
        Assert.Equal(14, providers.Count);
        Assert.Equal(14, providers.Select(value => value.Provider).Distinct().Count());
        Assert.True(providers.All(value => value.SupportsBatch));
        Assert.Equal(3, providers.Count(value => value.IsMultiStep));
        return Task.CompletedTask;
    }),
    ("silent Cloud requests preserve only credits actually charged", TestSilentCloudChargeAsync),
    ("single-shot providers use Rust request and response contracts", TestSingleShotProvidersAsync),
    ("the language a provider heard reaches the transcript", TestDetectedLanguageAsync),
    ("Dictation uses one request, validates audio, and never falls back", TestDictationAsync),
    ("multi-step providers execute upload poll parse and cleanup flows", TestMultiStepProvidersAsync),
    ("AssemblyAI STT-3.7 keeps the 1,000 keyterm cap and medical sends domain medical-v1", TestAssemblyAiStt37CreateRequestAsync),
    ("observer diagnostics redact credentials and request bodies", TestObserverRedactionAsync),
    ("retry policy retries transient responses deterministically", TestRetryAsync),
    ("the retry backoff budget stops a hard-down provider early", TestRetryBudgetAsync),
    ("SendWithRetryAsync: an HttpClient timeout gives up after one attempt as a Network timeout", TestRetryTimeoutAsync),
    ("SendWithRetryAsync: a non-timeout cancellation (Dispose mid-request) is Cancelled at once", TestRetryNonCallerCancellationAsync),
    ("SendWithRetryAsync: four connection failures give up as could not be reached", TestRetryConnectionCapAsync),
    ("unauthorized responses are classified without leaking provider bodies", TestUnauthorizedAsync),
    ("HyperWhisper Cloud with no account key is CloudAccountRequired, not Unauthorized", TestCloudAccountRequiredAsync),
    ("cancellation stops in-flight HTTP and returns structured cancellation", TestCancellationAsync),
    ("Meta transport rechecks WAV limits retry auth and diagnostics", TestMetaTransportGuardsAsync),
    ("vocabulary egress normalizes through the shared core", () =>
    {
        // The canonical rule: sanitize (strip <>, collapse whitespace runs, cap
        // the term at the core's 80 chars), drop empties, dedupe
        // case-insensitively keeping first-seen order and casing, then cap.
        string[] words = ["  API  ", "", "api", "Rust<script>", "multi\n  word", "   "];
        Assert.Equal(
            "API|Rustscript|multi word",
            string.Join('|', SharedCoreBridge.NormalizeVocabularyTerms(words, null)));
        Assert.Equal(
            "API|Rustscript",
            string.Join('|', SharedCoreBridge.NormalizeVocabularyTerms(words, 2)));
        // limit 0 is .Take(0), NOT "uncapped".
        Assert.Equal(0, SharedCoreBridge.NormalizeVocabularyTerms(words, 0).Count);
        Assert.Equal(0, SharedCoreBridge.NormalizeVocabularyTerms(null, null).Count);
        // Sanitization truncates at 80 characters.
        Assert.Equal(80, SharedCoreBridge.NormalizeVocabularyTerms(new[] { new string('x', 150) }, null)[0].Length);
        return Task.CompletedTask;
    }),
    ("inline base64 audio bodies assemble prefix + base64(file) + suffix", TestInlineBase64BodyAsync),
    ("a Cloud upload asks for HTTP/2, falling back to HTTP/1.1", TestCloudUploadPrefersHttp2Async),
    ("the account key goes to HyperWhisper Cloud in a header, never in a URL or to another provider", TestAccountKeyHeaderAsync),
    ("an account key that is not a legal header value is Unauthorized without a request", TestIllegalAccountKeyAsync),
    ("a followed redirect does not carry the account key", TestRedirectDropsAccountKeyAsync),
    ("typed multipart files survive the C# binding and keep audio file-backed", TestTypedMultipartFileAsync),
    // The no-speech diagnostic (issue #291). Windows and macOS both delegate
    // measurement, classification and Sentry grouping here, and neither head's
    // test suite runs on Linux — this is the only gate that executes the shared
    // classifier itself rather than compiling against it.
    ("the no-speech thresholds and dBFS maths stay in the shared core", () =>
    {
        Assert.Equal(0.01f, PortableNoSpeechDiagnostics.SilenceThreshold);
        Assert.Equal(-120.0, PortableNoSpeechDiagnostics.MinimumDbfs);
        Assert.Equal(-50.0, PortableNoSpeechDiagnostics.ConfirmedSilencePeakDbfs);
        Assert.Equal(-38.0, PortableNoSpeechDiagnostics.LowSignalRmsDbfs);
        Assert.Equal(0.06, PortableNoSpeechDiagnostics.LowSignalNonSilentRatio);

        // Digital silence and a negative amplitude report the floor, never
        // -infinity or NaN, which would poison the Sentry tag.
        Assert.Equal(-120.0, PortableNoSpeechDiagnostics.ToDbfs(0));
        Assert.Equal(-120.0, PortableNoSpeechDiagnostics.ToDbfs(-1));
        Assert.Equal(0.0, PortableNoSpeechDiagnostics.ToDbfs(1.0));

        // Floors, does NOT truncate: a negative buckets downward. Truncation
        // would put -38.2 in "-35dbfs" and shift every bucket in the facet.
        Assert.Equal("-40dbfs", PortableNoSpeechDiagnostics.BucketDbfs(-38.2));
        Assert.Equal("silent", PortableNoSpeechDiagnostics.BucketDbfs(-120.0));
        return Task.CompletedTask;
    }),
    ("summarizing an empty accumulation floors instead of dividing by zero", () =>
    {
        var empty = PortableNoSpeechDiagnostics.Summarize(new PortableSignalAccumulation(0, 0, 0, 0));
        Assert.Equal(-120.0, empty.PeakDbfs);
        Assert.Equal(-120.0, empty.RmsDbfs);
        Assert.Equal(0.0, empty.NonSilentRatio);

        var fullScale = PortableNoSpeechDiagnostics.Summarize(new PortableSignalAccumulation(4, 4, 4.0, 1.0));
        Assert.Equal(0.0, fullScale.PeakDbfs);
        Assert.Equal(0.0, fullScale.RmsDbfs);
        Assert.Equal(1.0, fullScale.NonSilentRatio);
        return Task.CompletedTask;
    }),
    ("the five no-speech arms are evaluated in the Windows order", () =>
    {
        static PortableNoSpeechOutcome Classify(
            bool analysisSucceeded,
            long? decodedSampleCount,
            bool emptyTranscriptWithoutFlag,
            bool backendNoSpeechDetected,
            double peakDbfs,
            double rmsDbfs,
            double nonSilentRatio)
            => PortableNoSpeechDiagnostics.Classify(new PortableNoSpeechInput(
                analysisSucceeded,
                decodedSampleCount,
                emptyTranscriptWithoutFlag,
                backendNoSpeechDetected,
                peakDbfs,
                rmsDbfs,
                nonSilentRatio));

        // 1. A failed analysis must stay ahead of everything: a zero sample
        //    count means nothing when no decode loop ran.
        Assert.Equal(
            PortableNoSpeechOutcome.NoSpeech,
            Classify(false, 0, false, true, -120, -120, 0));

        // 2. A zero-sample recording is a recorder failure with its own
        //    identity, even when the provider ALSO returned an empty transcript
        //    without its flag.
        Assert.Equal(
            PortableNoSpeechOutcome.EmptyRecording,
            Classify(true, 0, true, false, -120, -120, 0));

        // An unknown count (no read loop) is deliberately NOT empty.
        Assert.Equal(
            PortableNoSpeechOutcome.Skip,
            Classify(true, null, false, true, -120, -120, 0));

        // 3. An empty transcript with no flag is a provider anomaly whatever
        //    the signal looks like - it beats both skip arms below.
        Assert.Equal(
            PortableNoSpeechOutcome.NoSpeech,
            Classify(true, 48000, true, true, -95, -100, 0));

        // 4. Confirmed dead silence, which does not consult the backend flag.
        Assert.Equal(
            PortableNoSpeechOutcome.Skip,
            Classify(true, 48000, false, false, -80, -90, 0));
        Assert.Equal(
            PortableNoSpeechOutcome.NoSpeech,
            Classify(true, 48000, false, false, -40, -90, 0));

        // 5. The real HYPERWHISPER-PA/-QB/-VY sample the thresholds were tuned
        //    against, and the inclusive boundary.
        Assert.Equal(
            PortableNoSpeechOutcome.Skip,
            Classify(true, 48000, false, true, -30, -39.64, 0.046));
        Assert.Equal(
            PortableNoSpeechOutcome.Skip,
            Classify(true, 48000, false, true, -30, -38.0, 0.06));

        // BOTH low-signal conditions must hold - an OR would let one quiet
        // reading suppress a genuine backend-disagreement anomaly.
        Assert.Equal(
            PortableNoSpeechOutcome.NoSpeech,
            Classify(true, 48000, false, true, -30, -39.64, 0.5));
        Assert.Equal(
            PortableNoSpeechOutcome.NoSpeech,
            Classify(true, 48000, false, true, -30, -10.0, 0.046));

        // The cohort the diagnostic exists to catch: healthy speech energy and
        // no transcript.
        Assert.Equal(
            PortableNoSpeechOutcome.NoSpeech,
            Classify(true, 48000, false, true, -18.47, -22.0, 0.35));

        // A negative count cannot come from a decode loop; it takes the
        // "unknown" answer rather than wrapping into an enormous one.
        Assert.Equal(
            PortableNoSpeechOutcome.Skip,
            Classify(true, -5, false, true, -120, -120, 0));
        return Task.CompletedTask;
    }),
    ("the no-speech fingerprint keeps Windows' element order and each head's root", () =>
    {
        static string Fingerprint(string root, PortableModeIdentity? mode) => string.Join(
            "|",
            PortableNoSpeechDiagnostics.BuildFingerprint(root, "live_recording", "provider_no_speech", mode));

        // Byte-identical to what Windows emitted before #291 - its live Sentry
        // groups have to survive the move into the core.
        Assert.Equal(
            "transcription-no-speech|live_recording|provider_no_speech|local|whisper",
            Fingerprint("transcription-no-speech", new PortableModeIdentity("local", "groq", "whisper")));
        Assert.Equal(
            "transcription-no-speech|live_recording|provider_no_speech|cloud|groq",
            Fingerprint("transcription-no-speech", new PortableModeIdentity("cloud", "groq", "whisper")));

        // The root is the caller's and is NOT unified: sharing it would merge
        // macOS events into Windows' live issues.
        Assert.Equal(
            "macos-transcription-no-speech|live_recording|provider_no_speech|local|parakeet",
            Fingerprint("macos-transcription-no-speech", new PortableModeIdentity("local", "groq", "parakeet")));

        // The production regression: two local modes with different leftover
        // cloud vendors are ONE condition and must be one group.
        Assert.Equal(
            Fingerprint("transcription-no-speech", new PortableModeIdentity("local", "groq", "parakeet")),
            Fingerprint("transcription-no-speech", new PortableModeIdentity("local", "gemini", "parakeet")));

        // ...and a null or non-canonical provider type routes local just like
        // the dispatch sites do, so it must not re-split the same cohort.
        Assert.Equal(
            Fingerprint("transcription-no-speech", new PortableModeIdentity(null, "groq", "whisper")),
            Fingerprint("transcription-no-speech", new PortableModeIdentity("", "gemini", "whisper")));

        // "No mode at all" is a different fact from "a mode with nothing
        // written on it" - the nullable argument is what keeps them apart.
        var absent = Fingerprint("transcription-no-speech", null);
        var blank = Fingerprint("transcription-no-speech", new PortableModeIdentity(null, null, null));
        Assert.True(absent.EndsWith("|unknown|none", StringComparison.Ordinal), absent);
        Assert.True(blank.EndsWith("|local|none", StringComparison.Ordinal), blank);
        Assert.Equal(5, PortableNoSpeechDiagnostics.BuildFingerprint("r", "s", "d", null).Length);
        return Task.CompletedTask;
    }),
    ("the no-speech tags mask a local mode's stale cloud vendor", () =>
    {
        var staleLocal = new PortableModeIdentity("local", "groq", "whisper");
        Assert.Equal("none", PortableNoSpeechDiagnostics.CloudProviderTag(staleLocal));
        Assert.Equal("whisper", PortableNoSpeechDiagnostics.LocalEngineTag(staleLocal));

        Assert.Equal("groq", PortableNoSpeechDiagnostics.CloudProviderTag(
            new PortableModeIdentity("cloud", "groq", "whisper")));

        Assert.Equal("none", PortableNoSpeechDiagnostics.CloudProviderTag(null));
        Assert.Equal("none", PortableNoSpeechDiagnostics.LocalEngineTag(null));
        // Blank is not an engine.
        Assert.Equal("none", PortableNoSpeechDiagnostics.LocalEngineTag(
            new PortableModeIdentity("local", null, "  ")));
        return Task.CompletedTask;
    }),
    // Replays shared-conformance/health-vectors.json through the C# binding
    // (issue #779). The core decides why a provider health probe failed; the
    // Linux probe (ProviderMetadataHealthProbe) reads that reason through
    // SharedCoreBridge.GradeHealthResponse. Rust, Windows and macOS replay the
    // same file through their own mapping.
    ("provider health vectors match the core's reason across the binding", () =>
    {
        var path = Path.Combine(AppContext.BaseDirectory, "health-vectors.json");
        Assert.True(File.Exists(path), $"health-vectors.json not found at {path}");
        using var vectors = JsonDocument.Parse(File.ReadAllText(path));
        var rows = vectors.RootElement.GetProperty("cases");
        Assert.True(rows.GetArrayLength() >= 15 * 6, "health-vectors.json looks truncated");

        foreach (var row in rows.EnumerateArray())
        {
            var providerName = row.GetProperty("provider").GetString()!;
            var status = row.GetProperty("status").GetUInt16();
            var label = $"{providerName} {status}";
            Assert.True(
                Enum.TryParse<uniffi.hyperwhisper_core.HwProvider>(providerName, out var provider),
                $"{label}: the binding has no HwProvider named '{providerName}'");
            var want = row.GetProperty("reason").GetString() switch
            {
                "healthy" => uniffi.hyperwhisper_core.HwHealthReason.Healthy,
                "unauthorized" => uniffi.hyperwhisper_core.HwHealthReason.Unauthorized,
                "unreachable" => uniffi.hyperwhisper_core.HwHealthReason.Unreachable,
                var other => throw new InvalidOperationException($"{label}: unknown reason '{other}'"),
            };

            var verdict = uniffi.hyperwhisper_core.HyperwhisperCoreMethods.ParseHealthResponse(
                provider, new uniffi.hyperwhisper_core.HttpResponse(status, [], []));
            Assert.True(verdict.@reason == want, $"{label}: binding reason {verdict.@reason}, vectors say {want}");
            Assert.True(verdict.@healthy == row.GetProperty("healthy").GetBoolean(), $"{label}: healthy flag");
            Assert.True(SharedCoreBridge.GradeHealthResponse(provider, status) == want,
                $"{label}: SharedCoreBridge.GradeHealthResponse disagrees");
        }
        return Task.CompletedTask;
    }),
    // Replays shared-conformance/cloud-attempt-vectors.json (Rust-unification
    // piece 11): the core decides every step of a cloud attempt sequence, and
    // CloudTranscriptionService.SendWithRetryAsync drives it. Rust, Windows
    // smoke and macOS replay the same file.
    ("cloud attempt vectors match the core across the binding", () =>
    {
        var path = Path.Combine(AppContext.BaseDirectory, "cloud-attempt-vectors.json");
        Assert.True(File.Exists(path), $"cloud-attempt-vectors.json not found at {path}");
        var mismatches = SharedCoreBridge.ReplayCloudAttemptVectors(File.ReadAllText(path));
        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches));
        return Task.CompletedTask;
    }),
    // Replays shared-conformance/cloud-preflight-vectors.json (Rust-unification
    // piece 11 part 2): the core's preflight plan and final error-kind map, and
    // the CloudTranscriptionErrorCode this service builds from each (the
    // vector file's "dotnet" column). Rust, Windows smoke and macOS replay the
    // same file.
    ("cloud preflight and error-kind vectors match the core and this service", () =>
    {
        var path = Path.Combine(AppContext.BaseDirectory, "cloud-preflight-vectors.json");
        Assert.True(File.Exists(path), $"cloud-preflight-vectors.json not found at {path}");
        var mismatches = SharedCoreBridge.ReplayCloudPreflightVectors(
            File.ReadAllText(path),
            "dotnet",
            (error, status, _) =>
            {
                var failure = CloudTranscriptionService.MapFailure(error, CloudTranscriptionProvider.Deepgram, status);
                return (failure.Code.ToString(), failure.HttpStatus, failure.RetryAfterSeconds);
            },
            reason => CloudTranscriptionService.PreflightFailure(reason, CloudTranscriptionProvider.Deepgram).Code.ToString());
        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches));
        return Task.CompletedTask;
    }),
    ("cloud preflight: a BYOK key without an account sends; whitespace keys count as missing", TestPreflightCredentialFactsAsync),
    ("Dictation uploads a corrected copy of an unpatched WAV and leaves the file alone (#2654)", TestDictationUnpatchedWaveAsync),
    ("a very quiet WAV goes to the local engine raised to -1 dBFS; loud, silent, voiceless (hiss, breath) and unread files are left alone (#3199)", TestQuietSpeechGainAsync),
};

var failures = 0;
foreach (var test in tests)
{
    try
    {
        await test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception exception)
    {
        failures++;
        Console.Error.WriteLine($"FAIL {test.Name}: {exception}");
    }
}

Console.WriteLine($"{tests.Length - failures}/{tests.Length} tests passed");
return failures == 0 ? 0 : 1;

static PortablePostProcessingPrompt Prompt(
    string AppType = "other",
    string AppName = "",
    string Category = "",
    string Description = "",
    string TextFormat = "",
    string BrowserHost = "",
    string BrowserTabTitle = "",
    string FocusedElement = "",
    string FocusedContent = "",
    string ScreenOcrText = "",
    string AppTypeConfidence = "unknown",
    string AppTypeSource = "default",
    bool HasApplicationContext = false) =>
    SharedCoreBridge.BuildPostProcessingPrompt(new PortablePromptContext(
        "hyper", "", "british", "English", "", ["HyperWhisper"],
        true, true, false, "12:00", "UTC", "en-GB", "test-host",
        AppType, AppName, Category, Description, TextFormat, BrowserHost,
        BrowserTabTitle, FocusedElement, FocusedContent, ScreenOcrText,
        AppTypeConfidence, AppTypeSource, HasApplicationContext));

// The privacy flag is a required constructor argument — there is no default to
// fall back on. These cases assert wire shape, not the opt-out, so they pass the
// default-install answer: sharing on, which sends no header at all.
// The Linux composition suite covers `false` end to end.
static bool Sharing() => true;

static async Task TestSilentCloudChargeAsync()
{
    var audio = TempWaveAudio();
    try
    {
        foreach (var credits in new[] { 9.1, 0.0 })
        {
            var body = JsonSerializer.Serialize(new { no_speech_detected = true, cost = new { credits } });
            using var service = new CloudTranscriptionService(
                new RecordingHandler((_, _) => Json(body)), new StaticCredentials(), Sharing);
            var result = await service.TranscribeAsync(new(
                CloudTranscriptionProvider.HyperWhisperCloud, audio, "", BaseUrl: "https://routing.test"));
            Assert.Equal(1, result.Attempts);
            Assert.Equal(CloudTranscriptionErrorCode.NoSpeech, result.Failure!.Code);
            Assert.True(result.Failure.CreditsCharged == (credits > 0 ? credits : (double?)null));
        }
    }
    finally { File.Delete(audio); }
}

// With automatic language the answer says which one was heard. Filler words are chosen by it.
static async Task TestDetectedLanguageAsync()
{
    var audio = TempWaveAudio();
    try
    {
        foreach (var (body, expected) in new[]
        {
            ("{\"text\":\"um hello\",\"language\":\"english\"}", "english"),
            ("{\"text\":\"um hello\",\"language_code\":\"eng\"}", "eng"),
            ("{\"text\":\"um hello\",\"language\":null}", null),
            ("{\"text\":\"um hello\"}", null),
        })
        {
            using var service = new CloudTranscriptionService(
                new RecordingHandler((_, _) => Json(body)), new StaticCredentials(), Sharing);
            var result = await service.TranscribeAsync(new(
                CloudTranscriptionProvider.HyperWhisperCloud, audio, "", BaseUrl: "https://routing.test"));
            Assert.Equal(expected, result.Transcript!.DetectedLanguage);
        }
    }
    finally { File.Delete(audio); }
}

static async Task TestSingleShotProvidersAsync()
{
    var cases = new[]
    {
        new ProviderCase(CloudTranscriptionProvider.OpenAi, "whisper-1", "{\"text\":\"openai text\"}", "openai text"),
        new ProviderCase(CloudTranscriptionProvider.Groq, "whisper-large-v3", "{\"text\":\"groq text\"}", "groq text"),
        new ProviderCase(CloudTranscriptionProvider.ElevenLabs, "scribe_v2", "{\"text\":\"eleven text\"}", "eleven text"),
        new ProviderCase(CloudTranscriptionProvider.Mistral, "voxtral-mini-latest", "{\"text\":\"HyperWhisper_Cloud\"}", "HyperWhisper Cloud"),
        new ProviderCase(CloudTranscriptionProvider.Grok, "grok-2-audio", "{\"text\":\"grok text\"}", "grok text"),
        new ProviderCase(CloudTranscriptionProvider.Deepgram, "nova-3", "{\"results\":{\"channels\":[{\"alternatives\":[{\"transcript\":\"deepgram text\"}]}]}}", "deepgram text"),
        new ProviderCase(CloudTranscriptionProvider.AzureMai, "mai-1.5", "{\"text\":\"azure text\",\"cost\":{\"credits\":1.0}}", "azure text", true),
        new ProviderCase(CloudTranscriptionProvider.GoogleChirp, "chirp_3", "{\"text\":\"chirp text\",\"cost\":{\"credits\":1.0}}", "chirp text", true),
        new ProviderCase(CloudTranscriptionProvider.HyperWhisperCloud, "", "{\"text\":\"cloud text\",\"credits_remaining\":99}", "cloud text", true),
        new ProviderCase(CloudTranscriptionProvider.GeminiTranscribe, "gemini-3.5-transcribe", "{\"steps\":[{\"content\":[{\"text\":\"gemini transcribe text\"}]}]}", "gemini transcribe text"),
        new ProviderCase(CloudTranscriptionProvider.Meta, "muse-voice-transcribe-1.0", "{\"transcript\":\"meta text\",\"audioDurationMs\":1000}", "meta text"),
    };

    var audio = TempWaveAudio();
    try
    {
        foreach (var value in cases)
        {
            var handler = new RecordingHandler((_, _) => Json(value.Response));
            using var service = new CloudTranscriptionService(handler, new StaticCredentials(), Sharing);
            var request = new CloudTranscriptionRequest(
                value.Provider,
                audio,
                value.Model,
                Language: "en",
                Vocabulary: value.Provider == CloudTranscriptionProvider.Mistral ? ["HyperWhisper Cloud"] : ["UniFFI"],
                BaseUrl: value.UsesLicense ? "https://routing.test" : null,
                RoutedProvider: value.Provider switch
                {
                    CloudTranscriptionProvider.AzureMai => "azure-mai",
                    CloudTranscriptionProvider.GoogleChirp => "google-chirp",
                    _ => null,
                });
            var result = await service.TranscribeAsync(request);
            Assert.True(result.IsSuccess);
            Assert.Equal(value.Expected, result.Transcript!.Text);
            Assert.Equal(1, result.Attempts);
            Assert.NotNull(handler.LastRequest);
            Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
            Assert.True(handler.LastBodyLength > 0);
        }
    }
    finally
    {
        File.Delete(audio);
    }
}

/// <summary>
/// Issue #982: <c>SendAsync</c> ignores <c>HttpClient.DefaultRequestVersion</c>,
/// so a Rust-built request with no <c>Version</c> went out as HTTP/1.1. An
/// HTTP/1.1 request cannot share a pooled HTTP/2 connection, so on Windows the
/// first Cloud upload could not reuse the one its /warmup HEAD had opened.
/// </summary>
static async Task TestCloudUploadPrefersHttp2Async()
{
    var audio = TempWaveAudio();
    try
    {
        var handler = new RecordingHandler((_, _) =>
            Json("{\"text\":\"cloud text\",\"credits_remaining\":99}"));
        using var service = new CloudTranscriptionService(handler, new StaticCredentials(), Sharing);
        var result = await service.TranscribeAsync(new CloudTranscriptionRequest(
            CloudTranscriptionProvider.HyperWhisperCloud,
            audio,
            "",
            Language: "en",
            BaseUrl: "https://routing.test"));

        Assert.True(result.IsSuccess);
        Assert.Equal(HttpVersion.Version20, handler.LastRequest!.Version);
        Assert.Equal(HttpVersionPolicy.RequestVersionOrLower, handler.LastRequest.VersionPolicy);
    }
    finally
    {
        File.Delete(audio);
    }
}

static async Task TestAccountKeyHeaderAsync()
{
    var audio = TempWaveAudio();
    try
    {
        foreach (var provider in new[]
        {
            CloudTranscriptionProvider.HyperWhisperCloud, CloudTranscriptionProvider.AzureMai,
            CloudTranscriptionProvider.GoogleChirp, CloudTranscriptionProvider.OpenAi,
            CloudTranscriptionProvider.Deepgram, CloudTranscriptionProvider.ElevenLabs,
        })
        {
            var usesAccount = provider is CloudTranscriptionProvider.HyperWhisperCloud
                or CloudTranscriptionProvider.AzureMai or CloudTranscriptionProvider.GoogleChirp;
            var handler = new RecordingHandler((_, _) => Json("{\"text\":\"hello\"}"));
            using var service = new CloudTranscriptionService(handler, new StaticCredentials(), Sharing);
            await service.TranscribeAsync(new CloudTranscriptionRequest(
                provider, audio, "", Language: "en", BaseUrl: usesAccount ? "https://routing.test" : null));

            var sent = handler.LastRequest!;
            Assert.False(sent.RequestUri!.AbsoluteUri.Contains("test-license-key"));
            var carriesKey = sent.Headers.Any(header => header.Value.Any(value => value.Contains("test-license-key")));
            Assert.Equal(usesAccount, carriesKey);
            if (usesAccount)
                Assert.Equal("Bearer test-license-key", sent.Headers.Authorization!.ToString());
        }
    }
    finally
    {
        File.Delete(audio);
    }
}

static async Task TestIllegalAccountKeyAsync()
{
    var audio = TempWaveAudio();
    try
    {
        foreach (var key in new[] { "two words", "key\r\nX-Evil: 1", "key\0", "clé" })
        {
            var handler = new RecordingHandler((_, _) => Json("{\"text\":\"never\"}"));
            using var service = new CloudTranscriptionService(
                handler, new FixedCredentials(new CloudCredential(null, key, "test-device")), Sharing);
            var result = await service.TranscribeAsync(new CloudTranscriptionRequest(
                CloudTranscriptionProvider.HyperWhisperCloud, audio, "", BaseUrl: "https://routing.test"));
            Assert.Equal(CloudTranscriptionErrorCode.Unauthorized, result.Failure!.Code);
            Assert.True(handler.LastRequest is null);
        }
    }
    finally
    {
        File.Delete(audio);
    }
}

/// <summary>
/// Over real loopback sockets with the handler the Linux head uses: the first host
/// gets the key on the wire, the host it redirects to does not.
/// </summary>
static async Task TestRedirectDropsAccountKeyAsync()
{
    var audio = TempWaveAudio();
    using var first = StartLoopback(out var firstUrl);
    using var second = StartLoopback(out var secondUrl);
    try
    {
        using var service = new CloudTranscriptionService(new HttpClientHandler(), new StaticCredentials(), Sharing);
        var transcription = service.TranscribeAsync(new CloudTranscriptionRequest(
            CloudTranscriptionProvider.HyperWhisperCloud, audio, "", BaseUrl: firstUrl));

        var original = await first.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(20));
        var originalKey = original.Request.Headers["Authorization"];
        original.Response.StatusCode = 302;
        original.Response.RedirectLocation = secondUrl + "elsewhere";
        original.Response.Close();

        var followed = await second.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(20));
        var followedKey = followed.Request.Headers["Authorization"];
        followed.Response.Close("{\"text\":\"done\"}"u8.ToArray(), willBlock: false);
        await transcription;

        Assert.Equal("Bearer test-license-key", originalKey!);
        Assert.True(followedKey is null);
    }
    finally
    {
        File.Delete(audio);
    }
}

static HttpListener StartLoopback(out string url)
{
    using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
    {
        probe.Start();
        url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
    }
    var listener = new HttpListener();
    listener.Prefixes.Add(url);
    listener.Start();
    return listener;
}

/// <summary>
/// The <c>Body.JsonWithBase64File</c> transport: the platform, not Rust, splices
/// the base64 of the audio between the two JSON fragments Rust produced. It is
/// the only body variant where the audio bytes are assembled on this side, and
/// <c>RustHttpTransport.BuildRequestMessage</c>'s switch is not exhaustive — a
/// missing arm would send a body-less request rather than fail to compile. This
/// test is the guard for that.
/// </summary>
static async Task TestInlineBase64BodyAsync()
{
    // Deliberately 7 bytes: not a multiple of 3, so a wrong encoder that drops
    // the final partial group or forgets padding fails here.
    const string audioBytes = "abcdefg";
    var audio = TempAudio(audioBytes);
    try
    {
        var handler = new RecordingHandler((_, _) =>
            Json("{\"steps\":[{\"content\":[{\"text\":\"inline text\"}]}]}"));
        using var service = new CloudTranscriptionService(handler, new StaticCredentials(), Sharing);
        var result = await service.TranscribeAsync(new CloudTranscriptionRequest(
            CloudTranscriptionProvider.GeminiTranscribe,
            audio,
            "gemini-3.5-transcribe",
            Language: "en-US",
            Vocabulary: ["HyperWhisper"]));

        Assert.True(result.IsSuccess);
        Assert.Equal("inline text", result.Transcript!.Text);
        Assert.NotNull(handler.LastBody);

        var body = Encoding.UTF8.GetString(handler.LastBody!);
        // Valid JSON, with the audio inline where Rust left the placeholder.
        using var document = System.Text.Json.JsonDocument.Parse(body);
        var input = document.RootElement.GetProperty("input")[0];
        Assert.Equal("audio", input.GetProperty("type").GetString());
        Assert.Equal(
            Convert.ToBase64String(Encoding.UTF8.GetBytes(audioBytes)),
            input.GetProperty("data").GetString());
        Assert.Equal(
            "gemini-3.5-transcribe",
            document.RootElement.GetProperty("model").GetString());

        // Content-Length must match what was actually written, or HttpClient
        // would have thrown before we got here — assert it explicitly anyway.
        Assert.Equal(body.Length, handler.LastBodyLength);

        // The vendor rejects custom_vocabulary sent with either of these.
        var config = document.RootElement
            .GetProperty("generation_config")
            .GetProperty("transcription_config");
        Assert.True(config.TryGetProperty("custom_vocabulary", out _));
        Assert.False(config.TryGetProperty("diarization_mode", out _));
        Assert.False(config.TryGetProperty("timestamp_granularities", out _));
    }
    finally
    {
        File.Delete(audio);
    }
}

static async Task TestTypedMultipartFileAsync()
{
    var audio = TempAudio("streamed-audio-marker");
    try
    {
        var metadata = Encoding.UTF8.GetBytes("{\"mode\":\"PUSH_TO_TALK\"}");
        using var message = RustHttpTransport.BuildRequestMessage(new uniffi.hyperwhisper_core.HttpRequest(
            uniffi.hyperwhisper_core.HttpMethod.Post,
            "https://example.test/transcribe",
            [],
            new uniffi.hyperwhisper_core.Body.Multipart("test-boundary", [
                new uniffi.hyperwhisper_core.HwPart.InlineFile(
                    "request", "request.json", "application/json", metadata),
                new uniffi.hyperwhisper_core.HwPart.FileRef(
                    "audio", audio, "audio/wav", "audio.wav"),
            ])));

        Assert.NotNull(message.Content);
        var rendered = Encoding.UTF8.GetString(await message.Content!.ReadAsByteArrayAsync());
        Assert.True(rendered.Contains("name=\"request\"; filename=\"request.json\"", StringComparison.Ordinal)
            || rendered.Contains("name=request; filename=request.json", StringComparison.Ordinal));
        Assert.True(rendered.Contains("Content-Type: application/json", StringComparison.OrdinalIgnoreCase));
        Assert.True(rendered.Contains("{\"mode\":\"PUSH_TO_TALK\"}", StringComparison.Ordinal));
        Assert.True(rendered.Contains("name=\"audio\"; filename=\"audio.wav\"", StringComparison.Ordinal)
            || rendered.Contains("name=audio; filename=audio.wav", StringComparison.Ordinal));
        Assert.True(rendered.Contains("streamed-audio-marker", StringComparison.Ordinal));
    }
    finally
    {
        File.Delete(audio);
    }
}

static async Task TestObserverRedactionAsync()
{
    const string secret = "super-secret-api-key";
    const string audioMarker = "private-audio-body";
    var audio = TempAudio(audioMarker);
    try
    {
        var observer = new RecordingObserver();
        var handler = new RecordingHandler((_, _) => Json("{\"text\":\"safe\"}"));
        using var service = new CloudTranscriptionService(
            handler,
            new StaticCredentials(secret),
            Sharing,
            new ImmediateDelay(),
            observer);
        var result = await service.TranscribeAsync(new CloudTranscriptionRequest(
            CloudTranscriptionProvider.OpenAi,
            audio,
            "whisper-1"));
        Assert.True(result.IsSuccess);
        var diagnostics = string.Join("\n", observer.Events.Select(value => value.ToString()));
        Assert.DoesNotContain(secret, diagnostics);
        Assert.DoesNotContain(audioMarker, diagnostics);
        Assert.DoesNotContain("Authorization", diagnostics);
    }
    finally
    {
        File.Delete(audio);
    }
}

static async Task TestMultiStepProvidersAsync()
{
    var audio = TempAudio();
    try
    {
        var cases = new[]
        {
            new MultiStepCase(
                CloudTranscriptionProvider.AssemblyAi,
                "universal-2",
                [
                    Json("{\"upload_url\":\"https://upload.test/audio\"}"),
                    Json("{\"id\":\"transcript_abc\",\"status\":\"queued\"}"),
                    Json("{\"id\":\"transcript_abc\",\"status\":\"completed\",\"text\":\"assembly text\"}"),
                ],
                "assembly text",
                3),
            new MultiStepCase(
                CloudTranscriptionProvider.Soniox,
                "stt-async-v6",
                [
                    Json("{\"id\":\"file_abc\"}"),
                    Json("{\"id\":\"tx_123\"}"),
                    Json("{\"id\":\"tx_123\",\"status\":\"completed\"}"),
                    Json("{\"id\":\"tx_123\",\"text\":\"soniox text\"}"),
                    Json("{}"),
                    Json("{}"),
                ],
                "soniox text",
                4),
            new MultiStepCase(
                CloudTranscriptionProvider.Gemini,
                "gemini-3.8-flash",
                [
                    JsonWithHeader("", "X-Goog-Upload-URL", "https://upload.test/gemini"),
                    Json("{\"file\":{\"name\":\"files/abc\",\"uri\":\"https://gen.test/files/abc\",\"state\":\"ACTIVE\",\"mimeType\":\"audio/wav\"}}"),
                    Json("{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"gemini text\"}]}}]}"),
                    Json("{}"),
                ],
                "gemini text",
                3),
        };

        foreach (var value in cases)
        {
            var handler = new QueueHandler(value.Responses);
            using var service = new CloudTranscriptionService(
                handler,
                new StaticCredentials(),
                Sharing,
                new ImmediateDelay());
            var result = await service.TranscribeAsync(new CloudTranscriptionRequest(
                value.Provider,
                audio,
                value.Model));
            Assert.True(result.IsSuccess);
            Assert.Equal(value.Expected, result.Transcript!.Text);
            Assert.Equal(value.ExpectedAttempts, result.Attempts);
            Assert.Equal(0, handler.Remaining);
        }
    }
    finally
    {
        File.Delete(audio);
    }
}

/// <summary>
/// #3106: STT-3.7 accepts up to 1,000 keyterms like universal-3-5-pro. The cap is
/// keyed on a SET in hw-net (HIGH_KEYTERM_CAP_MODELS); a model missing from it
/// silently falls to 200. -medical strips to speech model assemblyai-stt-3-7 and
/// adds domain medical-v1.
/// </summary>
static async Task TestAssemblyAiStt37CreateRequestAsync()
{
    var audio = TempAudio();
    try
    {
        foreach (var (model, medical) in new[] { ("assemblyai-stt-3-7", false), ("assemblyai-stt-3-7-medical", true) })
        {
            string? createBody = null;
            RecordingHandler? handler = null;
            handler = new RecordingHandler((request, _) =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.EndsWith("/upload", StringComparison.Ordinal))
                {
                    return Json("{\"upload_url\":\"https://upload.test/audio\"}");
                }
                if (request.Method == HttpMethod.Post && path.EndsWith("/transcript", StringComparison.Ordinal))
                {
                    createBody = Encoding.UTF8.GetString(handler!.LastBody!);
                    return Json("{\"id\":\"transcript_abc\",\"status\":\"queued\"}");
                }
                return Json("{\"id\":\"transcript_abc\",\"status\":\"completed\",\"text\":\"stt37 text\",\"language_code\":\"en_us\"}");
            });
            using var service = new CloudTranscriptionService(handler, new StaticCredentials(), Sharing, new ImmediateDelay());
            var result = await service.TranscribeAsync(new CloudTranscriptionRequest(
                CloudTranscriptionProvider.AssemblyAi,
                audio,
                model,
                Vocabulary: [.. Enumerable.Range(0, 1001).Select(index => $"t{index}")]));

            Assert.True(result.IsSuccess);
            Assert.Equal("stt37 text", result.Transcript!.Text);
            Assert.Equal("en_us", result.Transcript.DetectedLanguage);
            Assert.NotNull(createBody);
            using var document = JsonDocument.Parse(createBody!);
            var root = document.RootElement;
            Assert.Equal("assemblyai-stt-3-7", root.GetProperty("speech_models")[0].GetString());
            Assert.Equal(1000, root.GetProperty("keyterms_prompt").GetArrayLength());
            if (medical)
            {
                Assert.Equal("medical-v1", root.GetProperty("domain").GetString());
            }
            else
            {
                Assert.False(root.TryGetProperty("domain", out _));
            }
        }
    }
    finally
    {
        File.Delete(audio);
    }
}

static async Task TestRetryAsync()
{
    var count = 0;
    var audio = TempAudio();
    try
    {
        var handler = new RecordingHandler((_, _) =>
        {
            count++;
            return count == 1
                ? Json("{\"error\":\"temporary\"}", HttpStatusCode.ServiceUnavailable)
                : Json("{\"text\":\"after retry\"}");
        });
        var delay = new ImmediateDelay();
        using var service = new CloudTranscriptionService(handler, new StaticCredentials(), Sharing, delay);
        var result = await service.TranscribeAsync(new CloudTranscriptionRequest(
            CloudTranscriptionProvider.Groq,
            audio,
            "whisper-large-v3"));
        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.Attempts);
        Assert.Equal(1, delay.Delays.Count);
        Assert.True(delay.Delays[0] > TimeSpan.Zero);
    }
    finally
    {
        File.Delete(audio);
    }
}

// Piece 11: only HttpClient's own timeout (TaskCanceledException wrapping a
// TimeoutException) is a timeout. It gives up on the first one (cap 1): no
// second upload, no sleep.
static async Task TestRetryTimeoutAsync()
{
    var audio = TempAudio();
    try
    {
        var sends = 0;
        var handler = new RecordingHandler((HttpRequestMessage _, CancellationToken _) =>
        {
            sends++;
            return Task.FromException<HttpResponseMessage>(
                new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException()));
        });
        var delay = new ImmediateDelay();
        using var service = new CloudTranscriptionService(handler, new StaticCredentials(), Sharing, delay);
        var result = await service.TranscribeAsync(new CloudTranscriptionRequest(
            CloudTranscriptionProvider.Groq, audio, "whisper-large-v3"));
        Assert.False(result.IsSuccess);
        Assert.Equal(CloudTranscriptionErrorCode.Network, result.Failure!.Code);
        Assert.True(result.Failure.Message.Contains("timed out"), result.Failure.Message);
        Assert.Equal(1, sends);
        Assert.Equal(1, result.Attempts);
        Assert.Equal(0, delay.Delays.Count);
    }
    finally
    {
        File.Delete(audio);
    }
}

// Review of #3164: a cancellation the caller did not ask for and that is not an
// HttpClient timeout (Dispose() cancels the in-flight send) must stay Cancelled
// at once, as before piece 11, and not be retried into the disposed client.
static async Task TestRetryNonCallerCancellationAsync()
{
    var audio = TempAudio();
    try
    {
        // A bare OperationCanceledException from the handler.
        var sends = 0;
        var bare = new RecordingHandler((HttpRequestMessage _, CancellationToken _) =>
        {
            sends++;
            return Task.FromException<HttpResponseMessage>(new OperationCanceledException());
        });
        var delay = new ImmediateDelay();
        using (var service = new CloudTranscriptionService(bare, new StaticCredentials(), Sharing, delay))
        {
            var result = await service.TranscribeAsync(new CloudTranscriptionRequest(
                CloudTranscriptionProvider.Groq, audio, "whisper-large-v3"));
            Assert.Equal(CloudTranscriptionErrorCode.Cancelled, result.Failure!.Code);
            Assert.Equal(1, sends);
            Assert.Equal(0, delay.Delays.Count);
        }

        // The service disposed while its request is in flight.
        CloudTranscriptionService? disposing = null;
        var disposeSends = 0;
        var hanging = new RecordingHandler(async (_, token) =>
        {
            disposeSends++;
            disposing!.Dispose();
            await Task.Delay(Timeout.Infinite, token);
            return Json("{}");
        });
        var disposeDelay = new ImmediateDelay();
        disposing = new CloudTranscriptionService(hanging, new StaticCredentials(), Sharing, disposeDelay);
        var disposed = await disposing.TranscribeAsync(new CloudTranscriptionRequest(
            CloudTranscriptionProvider.Groq, audio, "whisper-large-v3"));
        Assert.Equal(CloudTranscriptionErrorCode.Cancelled, disposed.Failure!.Code);
        Assert.Equal(1, disposeSends);
        Assert.Equal(0, disposeDelay.Delays.Count);
    }
    finally
    {
        File.Delete(audio);
    }
}

// Four connection-level failures (HttpRequestException): four sends, the core's
// 1s/2s/4s backoff between them, then "could not be reached". Unchanged by piece 11.
static async Task TestRetryConnectionCapAsync()
{
    var audio = TempAudio();
    try
    {
        var sends = 0;
        var handler = new RecordingHandler((HttpRequestMessage _, CancellationToken _) =>
        {
            sends++;
            return Task.FromException<HttpResponseMessage>(new HttpRequestException("Connection refused"));
        });
        var delay = new ImmediateDelay();
        var observer = new RecordingObserver();
        using var service = new CloudTranscriptionService(handler, new StaticCredentials(), Sharing, delay, observer);
        var result = await service.TranscribeAsync(new CloudTranscriptionRequest(
            CloudTranscriptionProvider.Groq, audio, "whisper-large-v3"));
        Assert.False(result.IsSuccess);
        Assert.Equal(CloudTranscriptionErrorCode.Network, result.Failure!.Code);
        Assert.True(result.Failure.Message.Contains("could not be reached"), result.Failure.Message);
        Assert.Equal(4, sends);
        Assert.Equal(4, result.Attempts);
        Assert.True(
            delay.Delays.SequenceEqual([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)]),
            string.Join(", ", delay.Delays));
        Assert.Equal(4, observer.Events.Count);
        Assert.True(observer.Events.All(e => e.Status is null));
    }
    finally
    {
        File.Delete(audio);
    }
}

// Issue #379: an always-503 provider used to burn all 8 core attempts, which is
// 1+2+4+8+16+32+64 = 127s of sleep and a ~150s user-visible hang. The budget cuts
// the sequence at the attempt whose next sleep would push the RUNNING TOTAL of
// backoff past it.
static async Task TestRetryBudgetAsync()
{
    var audio = TempAudio();
    try
    {
        // A 5s budget. The delays ACCUMULATE: 1s (total 1s) and 2s (total 3s)
        // both fit, and the third would take the total to 7s, so exactly 3
        // requests go out and 2 delays are taken.
        //
        // This is the assertion that pins accumulation. If the running total were
        // reset each iteration — or were a wall clock that an ImmediateDelay
        // never advances — every individual delay up to 4s would fit on its own
        // and the sequence would run to 4 sends / 3 delays instead.
        var budgeted = new ImmediateDelay();
        var budgetedSends = 0;
        var budgetedHandler = new RecordingHandler((_, _) =>
        {
            budgetedSends++;
            return Json("{\"error\":\"provider down\"}", HttpStatusCode.ServiceUnavailable);
        });
        using (var service = new CloudTranscriptionService(
            budgetedHandler, new StaticCredentials(), Sharing, budgeted, observer: null, retryBudgetMs: 5_000))
        {
            var result = await service.TranscribeAsync(new CloudTranscriptionRequest(
                CloudTranscriptionProvider.Groq, audio, "whisper-large-v3"));
            Assert.False(result.IsSuccess);
            Assert.Equal(3, budgetedSends);
            Assert.Equal(3, result.Attempts);
            Assert.Equal(2, budgeted.Delays.Count);
            // And the delays really were the core's series, not a single long one.
            Assert.Equal(TimeSpan.FromMilliseconds(1_000), budgeted.Delays[0]);
            Assert.Equal(TimeSpan.FromMilliseconds(2_000), budgeted.Delays[1]);
        }

        // budgetMs 0 is unbounded — the pre-#379 behaviour, all 8 core attempts.
        // This is the proof the parameter reaches the core rather than being
        // clamped somewhere on the way.
        var unbounded = new ImmediateDelay();
        var unboundedSends = 0;
        var unboundedHandler = new RecordingHandler((_, _) =>
        {
            unboundedSends++;
            return Json("{\"error\":\"provider down\"}", HttpStatusCode.ServiceUnavailable);
        });
        using (var service = new CloudTranscriptionService(
            unboundedHandler, new StaticCredentials(), Sharing, unbounded, observer: null, retryBudgetMs: 0))
        {
            var result = await service.TranscribeAsync(new CloudTranscriptionRequest(
                CloudTranscriptionProvider.Groq, audio, "whisper-large-v3"));
            Assert.False(result.IsSuccess);
            Assert.Equal((int)uniffi.hyperwhisper_core.HyperwhisperCoreMethods.RetryMaxAttempts(), unboundedSends);
            Assert.Equal(7, unbounded.Delays.Count);
        }

        // REGRESSION GUARD (review round 1, finding A1): the budget counts the
        // BACKOFF, never the requests' own duration. A slow attempt must not cost
        // the sequence a retry — otherwise a large file import, whose every
        // attempt legitimately runs for minutes, would get none at all.
        //
        // A 1.5s budget: the 1s sleep fits, the 2s one does not, so 2 requests go
        // out however long each takes. The handler burns a full second per
        // attempt, which under a wall-clock budget would have given up after ONE
        // request (1 000ms spent + a 1 000ms sleep = 2 000ms > 1 500ms).
        var slow = new ImmediateDelay();
        var slowSends = 0;
        var slowHandler = new RecordingHandler(async (_, token) =>
        {
            slowSends++;
            await Task.Delay(TimeSpan.FromMilliseconds(1_000), token);
            return Json("{\"error\":\"provider down\"}", HttpStatusCode.ServiceUnavailable);
        });
        using (var service = new CloudTranscriptionService(
            slowHandler, new StaticCredentials(), Sharing, slow, observer: null, retryBudgetMs: 1_500))
        {
            var result = await service.TranscribeAsync(new CloudTranscriptionRequest(
                CloudTranscriptionProvider.Groq, audio, "whisper-large-v3"));
            Assert.False(result.IsSuccess);
            Assert.Equal(2, slowSends);
            Assert.Equal(1, slow.Delays.Count);
        }
    }
    finally
    {
        File.Delete(audio);
    }
}

static async Task TestUnauthorizedAsync()
{
    const string hostileBody = "credential=must-not-surface";
    var audio = TempAudio();
    try
    {
        var handler = new RecordingHandler((_, _) => Json(hostileBody, HttpStatusCode.Unauthorized));
        using var service = new CloudTranscriptionService(handler, new StaticCredentials(), Sharing);
        var result = await service.TranscribeAsync(new CloudTranscriptionRequest(
            CloudTranscriptionProvider.OpenAi,
            audio,
            "whisper-1"));
        Assert.False(result.IsSuccess);
        Assert.Equal(CloudTranscriptionErrorCode.Unauthorized, result.Failure!.Code);
        Assert.Equal(401, result.Failure.HttpStatus);
        Assert.DoesNotContain(hostileBody, result.Failure.Message);
    }
    finally
    {
        File.Delete(audio);
    }
}

static async Task TestCloudAccountRequiredAsync()
{
    // Issue #1487: the Local API answers MISSING_API_KEY for this case on
    // /transcribe and /post-process alike, so it must not share Unauthorized
    // with a provider's 401 (which stays ENGINE_UNAVAILABLE on Linux).
    var audio = TempAudio();
    try
    {
        var handler = new RecordingHandler((_, _) => Json("{\"text\":\"never\"}"));
        using var service = new CloudTranscriptionService(handler, new NoAccountKeyCredentials(), Sharing);
        var result = await service.TranscribeAsync(new CloudTranscriptionRequest(
            CloudTranscriptionProvider.HyperWhisperCloud,
            audio,
            "nova-3"));
        Assert.Equal(CloudTranscriptionErrorCode.CloudAccountRequired, result.Failure!.Code);
        Assert.True(handler.LastRequest is null);

        var byok = await service.TranscribeAsync(new CloudTranscriptionRequest(
            CloudTranscriptionProvider.OpenAi,
            audio,
            "whisper-1"));
        Assert.Equal(CloudTranscriptionErrorCode.Unauthorized, byok.Failure!.Code);
    }
    finally
    {
        File.Delete(audio);
    }
}

// Piece 11 part 2: the core's preflight decides from the credential facts. A
// BYOK provider needs only its own key (no HyperWhisper account); an account
// provider needs only the account. A whitespace-only value is not a credential.
static async Task TestPreflightCredentialFactsAsync()
{
    var audio = TempAudio();
    try
    {
        var handler = new RecordingHandler((_, _) => Json("{\"text\":\"hello\"}"));
        using var byokOnly = new CloudTranscriptionService(handler, new FixedCredentials(new CloudCredential("sk-test", null, null)), Sharing);
        var sent = await byokOnly.TranscribeAsync(new CloudTranscriptionRequest(CloudTranscriptionProvider.OpenAi, audio, "whisper-1"));
        Assert.True(sent.IsSuccess, sent.Failure?.Message ?? "");
        Assert.True(handler.LastRequest is not null);

        var account = await byokOnly.TranscribeAsync(new CloudTranscriptionRequest(CloudTranscriptionProvider.AzureMai, audio, "mai-transcribe-2"));
        Assert.Equal(CloudTranscriptionErrorCode.CloudAccountRequired, account.Failure!.Code);

        var blankHandler = new RecordingHandler((_, _) => Json("{\"text\":\"never\"}"));
        using var blank = new CloudTranscriptionService(blankHandler, new FixedCredentials(new CloudCredential("   ", "  ", "test-device")), Sharing);
        var noKey = await blank.TranscribeAsync(new CloudTranscriptionRequest(CloudTranscriptionProvider.Deepgram, audio, "nova-3"));
        Assert.Equal(CloudTranscriptionErrorCode.Unauthorized, noKey.Failure!.Code);
        var noAccount = await blank.TranscribeAsync(new CloudTranscriptionRequest(CloudTranscriptionProvider.HyperWhisperCloud, audio, "nova-3"));
        Assert.Equal(CloudTranscriptionErrorCode.CloudAccountRequired, noAccount.Failure!.Code);
        Assert.True(blankHandler.LastRequest is null);

        // A header Retry-After wins over the error's own.
        var rate = CloudTranscriptionService.MapFailure(
            new uniffi.hyperwhisper_core.HwTranscriptionException.RateLimited(30), CloudTranscriptionProvider.Deepgram, 429, retryAfter: 7);
        Assert.Equal(7, rate.RetryAfterSeconds);
        var noHeader = CloudTranscriptionService.MapFailure(
            new uniffi.hyperwhisper_core.HwTranscriptionException.RateLimited(30), CloudTranscriptionProvider.Deepgram, 429);
        Assert.Equal(30, noHeader.RetryAfterSeconds);
        // A provider value this build does not define is the router's "not supported".
        Assert.Equal(CloudTranscriptionErrorCode.InvalidRequest,
            (await blank.TranscribeAsync(new CloudTranscriptionRequest((CloudTranscriptionProvider)99, audio, "x"))).Failure!.Code);
    }
    finally
    {
        File.Delete(audio);
    }
}

static async Task TestCancellationAsync()
{
    var audio = TempAudio();
    try
    {
        var handler = new RecordingHandler(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Json("{\"text\":\"never\"}");
        });
        using var service = new CloudTranscriptionService(handler, new StaticCredentials(), Sharing);
        using var source = new CancellationTokenSource();
        source.CancelAfter(TimeSpan.FromMilliseconds(20));
        var result = await service.TranscribeAsync(
            new CloudTranscriptionRequest(CloudTranscriptionProvider.OpenAi, audio, "whisper-1"),
            source.Token);
        Assert.Equal(CloudTranscriptionErrorCode.Cancelled, result.Failure!.Code);
        Assert.Equal(1, result.Attempts);
    }
    finally
    {
        File.Delete(audio);
    }
}

static async Task TestMetaTransportGuardsAsync()
{
    const string secret = "meta-secret-never-diagnose";
    var audio = TempWaveAudio();
    try
    {
        var attempts = 0;
        var observer = new RecordingObserver();
        var handler = new RecordingHandler((_, _) => ++attempts == 1
            ? Json("{\"error\":\"temporary\"}", HttpStatusCode.ServiceUnavailable)
            : Json("{\"transcript\":\"meta retry\",\"audioDurationMs\":1}"));
        using var service = new CloudTranscriptionService(
            handler, new StaticCredentials(secret), Sharing, new ImmediateDelay(), observer);
        var result = await service.TranscribeAsync(new CloudTranscriptionRequest(
            CloudTranscriptionProvider.Meta, audio, "muse-voice-transcribe-1.0"));
        Assert.True(result.IsSuccess && result.Attempts == 2);
        Assert.DoesNotContain(secret, string.Join('\n', observer.Events));

        using var unauthorized = new CloudTranscriptionService(
            new RecordingHandler((_, _) => Json(secret, HttpStatusCode.Forbidden)),
            new StaticCredentials(secret), Sharing);
        var rejected = await unauthorized.TranscribeAsync(new CloudTranscriptionRequest(
            CloudTranscriptionProvider.Meta, audio, "muse-voice-transcribe-1.0"));
        Assert.Equal(CloudTranscriptionErrorCode.Unauthorized, rejected.Failure!.Code);
        Assert.DoesNotContain(secret, rejected.Failure.Message);

        var invalid = TempAudio("not-a-wave");
        try
        {
            var calls = 0;
            using var invalidService = new CloudTranscriptionService(
                new RecordingHandler((_, _) => { calls++; return Json("{}"); }),
                new StaticCredentials(secret), Sharing);
            var invalidResult = await invalidService.TranscribeAsync(new CloudTranscriptionRequest(
                CloudTranscriptionProvider.Meta, invalid, "muse-voice-transcribe-1.0"));
            Assert.Equal(CloudTranscriptionErrorCode.InvalidRequest, invalidResult.Failure!.Code);
            Assert.Equal(0, calls);
        }
        finally { File.Delete(invalid); }

        await using (var stream = new FileStream(audio, FileMode.Open, FileAccess.Write, FileShare.None))
            stream.SetLength(32L * 1024 * 1024 + 1);
        var oversizedCalls = 0;
        using var oversizedService = new CloudTranscriptionService(
            new RecordingHandler((_, _) => { oversizedCalls++; return Json("{}"); }),
            new StaticCredentials(secret), Sharing);
        var oversized = await oversizedService.TranscribeAsync(new CloudTranscriptionRequest(
            CloudTranscriptionProvider.HyperWhisperCloud, audio, string.Empty,
            RoutedProvider: "meta", RoutedModel: "muse-voice-transcribe-1.0"));
        Assert.Equal(CloudTranscriptionErrorCode.FileTooLarge, oversized.Failure!.Code);
        Assert.Equal(0, oversizedCalls);
    }
    finally { File.Delete(audio); }
}

static string TempAudio(string content = "RIFF-test-audio")
{
    var path = Path.Combine(Path.GetTempPath(), $"hyperwhisper-shared-{Guid.NewGuid():N}.wav");
    File.WriteAllText(path, content);
    return path;
}

static async Task TestDictationAsync()
{
    var audio = TempWaveAudio();
    var original = File.ReadAllBytes(audio);
    try
    {
        foreach (var (body, expected, failure) in new (string, string?, CloudTranscriptionErrorCode?)[] {
            ("{\"text\":\"um raw\",\"llm_response\":\"Clean text.\"}", "Clean text.", null),
            ("{\"text\":\"raw\",\"llm_response\":null}", "raw", null),
            ("{\"text\":\"raw\",\"llm_response\":\"  \"}", "raw", null),
            ("{\"text\":\"\",\"llm_response\":null}", null, CloudTranscriptionErrorCode.NoSpeech),
            ("not json", null, CloudTranscriptionErrorCode.InvalidRequest),
        })
        {
            var calls = 0;
            var handler = new RecordingHandler((_, _) => { calls++; return Json(body); });
            using var service = new CloudTranscriptionService(handler, new StaticCredentials(), Sharing);
            var result = await service.TranscribeAsync(new(CloudTranscriptionProvider.AssemblyAi, audio,
                "dictation", Language: "ja-JP", Vocabulary: ["HyperWhisper"], Prompt: "unrelated Gemini prompt"));
            Assert.Equal(1, calls);
            if (failure.HasValue) Assert.Equal(failure.Value, result.Failure!.Code);
            else Assert.Equal(expected!, result.Transcript!.Text);
            Assert.Equal("https://dictation.assemblyai.com/v1/transcribe/live", handler.LastRequest!.RequestUri!.ToString());
            var multipart = Encoding.UTF8.GetString(handler.LastBody!);
            Assert.True(multipart.IndexOf("name=config", StringComparison.Ordinal) < multipart.IndexOf("name=audio", StringComparison.Ordinal));
            Assert.True(multipart.Contains("application/json"));
            Assert.True(multipart.Contains("audio/wav"));
            Assert.True(multipart.Contains("\"language_codes\":[\"ja\"]"));
            Assert.True(multipart.Contains("HyperWhisper"));
            Assert.False(multipart.Contains("stt_prompt"));
            Assert.False(multipart.Contains("llm_instruction"));
            Assert.Equal("test-api-key", handler.LastRequest.Headers.GetValues("Authorization").Single());
        }
        foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.InternalServerError })
        {
            var calls = 0;
            var handler = new RecordingHandler((_, _) => { calls++; return Json("{}", status); });
            using var service = new CloudTranscriptionService(handler, new StaticCredentials(), Sharing);
            var result = await service.TranscribeAsync(new(CloudTranscriptionProvider.AssemblyAi, audio, "dictation", Language: "en"));
            Assert.False(result.IsSuccess);
            Assert.Equal(1, calls); // No sync/async fallback or duplicate paid request.
        }
        foreach (var language in new string?[] { null, "auto", "pl" })
        {
            var handler = new RecordingHandler((HttpRequestMessage _, CancellationToken _) => Task.FromException<HttpResponseMessage>(new Exception("Invalid language reached HTTP")));
            using var service = new CloudTranscriptionService(handler, new StaticCredentials(), Sharing);
            var result = await service.TranscribeAsync(new(CloudTranscriptionProvider.AssemblyAi, audio, "dictation", Language: language));
            Assert.Equal(CloudTranscriptionErrorCode.InvalidRequest, result.Failure!.Code);
            Assert.True(result.Failure.Message.Contains("language"));
        }
        // True 120s is accepted; one sample over fails even with a valid RIFF length.
        foreach (var samples in new[] { 120 * 16000, 120 * 16000 + 1 })
        {
            var bytes = new byte[44 + samples * 2];
            original.AsSpan(0, 44).CopyTo(bytes);
            BitConverter.GetBytes(bytes.Length - 8).CopyTo(bytes, 4);
            BitConverter.GetBytes(samples * 2).CopyTo(bytes, 40);
            File.WriteAllBytes(audio, bytes);
            var handler = new RecordingHandler((_, _) => Json("{\"text\":\"boundary\"}"));
            using var service = new CloudTranscriptionService(handler, new StaticCredentials(), Sharing);
            var result = await service.TranscribeAsync(new(CloudTranscriptionProvider.AssemblyAi, audio, "dictation", Language: "en"));
            Assert.Equal(samples == 120 * 16000, result.IsSuccess);
            if (!result.IsSuccess) { Assert.True(result.Failure!.Message.Contains("120")); Assert.True(handler.LastRequest is null); }
        }
        // Corrupt RIFF extent, float encoding, inconsistent rate/alignment and partial frames.
        foreach (var offset in new[] { 4, 20, 28, 32, 34, 40 })
        {
            var bytes = original.ToArray(); bytes[offset]++;
            File.WriteAllBytes(audio, bytes);
            var handler = new RecordingHandler((HttpRequestMessage _, CancellationToken _) => Task.FromException<HttpResponseMessage>(new Exception("Malformed WAV reached HTTP")));
            using var service = new CloudTranscriptionService(handler, new StaticCredentials(), Sharing);
            var result = await service.TranscribeAsync(new(CloudTranscriptionProvider.AssemblyAi, audio, "dictation", Language: "en"));
            Assert.Equal(CloudTranscriptionErrorCode.InvalidRequest, result.Failure!.Code);
        }
        File.WriteAllBytes(audio, original);
        var domainHandler = new RecordingHandler((_, _) => Json("{}"));
        using (var domainService = new CloudTranscriptionService(domainHandler, new StaticCredentials(), Sharing))
        {
            var rejected = await domainService.TranscribeAsync(new(CloudTranscriptionProvider.AssemblyAi, audio, "dictation", Language: "en", RoutedDomain: "medical"));
            Assert.Equal(CloudTranscriptionErrorCode.InvalidRequest, rejected.Failure!.Code);
            Assert.True(domainHandler.LastRequest is null);
        }
        // The same adapter is called directly by Windows; prove its raw/cleaned contract
        // without a platform runtime or a separate reimplementation of the transport.
        var directHandler = new RecordingHandler((_, _) => Json("{\"text\":\"raw\",\"llm_response\":\"clean\"}"));
        using (var client = new HttpClient(directHandler))
        {
            var parameters = new uniffi.hyperwhisper_core.TranscribeParams("test-api-key", "dictation", "nb-NO", [], null, null,
                audio, "application/octet-stream", null, null, null, null, null, null, false);
            var transcript = await AssemblyAiDictation.TranscribeAsync(parameters, client, default);
            Assert.Equal("clean", transcript.text);
            Assert.True(Encoding.UTF8.GetString(directHandler.LastBody!).Contains("\"language_codes\":[\"no\"]"));
        }
        var timeoutHandler = new RecordingHandler((HttpRequestMessage _, CancellationToken _) =>
            Task.FromException<HttpResponseMessage>(new OperationCanceledException()));
        using (var timeoutService = new CloudTranscriptionService(timeoutHandler, new StaticCredentials(), Sharing))
        {
            var timedOut = await timeoutService.TranscribeAsync(new(CloudTranscriptionProvider.AssemblyAi, audio, "dictation", Language: "en"));
            Assert.Equal(CloudTranscriptionErrorCode.ProviderUnavailable, timedOut.Failure!.Code);
            Assert.True(timedOut.Failure.Message.Contains("timed out"));
        }
        using var cts = new CancellationTokenSource();
        var hanging = new RecordingHandler(async (_, token) => {
            cts.Cancel(); await Task.Delay(Timeout.Infinite, token); return Json("{}");
        });
        using var cancelledService = new CloudTranscriptionService(hanging, new StaticCredentials(), Sharing);
        var cancelled = await cancelledService.TranscribeAsync(new(CloudTranscriptionProvider.AssemblyAi, audio, "dictation", Language: "en"), cts.Token);
        Assert.Equal(CloudTranscriptionErrorCode.Cancelled, cancelled.Failure!.Code);
    }
    finally { File.Delete(audio); }
}

static string TempWaveAudio()
{
    var path = Path.Combine(Path.GetTempPath(), $"hyperwhisper-shared-{Guid.NewGuid():N}.wav");
    var bytes = new byte[46];
    "RIFF"u8.CopyTo(bytes); BitConverter.GetBytes(38).CopyTo(bytes, 4);
    "WAVEfmt "u8.CopyTo(bytes.AsSpan(8)); BitConverter.GetBytes(16).CopyTo(bytes, 16);
    BitConverter.GetBytes((ushort)1).CopyTo(bytes, 20);
    BitConverter.GetBytes((ushort)1).CopyTo(bytes, 22);
    BitConverter.GetBytes(16_000).CopyTo(bytes, 24);
    BitConverter.GetBytes(32_000).CopyTo(bytes, 28);
    BitConverter.GetBytes((ushort)2).CopyTo(bytes, 32);
    BitConverter.GetBytes((ushort)16).CopyTo(bytes, 34);
    "data"u8.CopyTo(bytes.AsSpan(36)); BitConverter.GetBytes(2).CopyTo(bytes, 40);
    File.WriteAllBytes(path, bytes);
    return path;
}

static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
{
    Content = new StringContent(body, Encoding.UTF8, "application/json"),
};

static HttpResponseMessage JsonWithHeader(string body, string name, string value)
{
    var response = Json(body);
    response.Headers.TryAddWithoutValidation(name, value);
    return response;
}

// #2654: a header that was never patched (crash-interrupted recorder: RIFF 36 + data 0;
// piped ffmpeg: 0xFFFFFFFF for both) passes the file-import preflight, so Dictation must
// read its audio to the end of the file and upload a corrected copy, not refuse it.
static async Task TestDictationUnpatchedWaveAsync()
{
    const int samples = 1000;
    var audio = new byte[samples * 2];
    for (var i = 0; i < audio.Length; i++) audio[i] = (byte)(i * 7 + 3);
    static byte[] Wave(uint riff, uint data, byte[] audio, byte[]? before = null, int tail = 0)
    {
        before ??= [];
        var bytes = new byte[44 + before.Length + audio.Length + tail];
        "RIFF"u8.CopyTo(bytes); BitConverter.GetBytes(riff).CopyTo(bytes, 4);
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8)); BitConverter.GetBytes(16).CopyTo(bytes, 16);
        BitConverter.GetBytes((ushort)1).CopyTo(bytes, 20);
        BitConverter.GetBytes((ushort)1).CopyTo(bytes, 22);
        BitConverter.GetBytes(16_000).CopyTo(bytes, 24);
        BitConverter.GetBytes(32_000).CopyTo(bytes, 28);
        BitConverter.GetBytes((ushort)2).CopyTo(bytes, 32);
        BitConverter.GetBytes((ushort)16).CopyTo(bytes, 34);
        before.CopyTo(bytes, 36);
        "data"u8.CopyTo(bytes.AsSpan(36 + before.Length)); BitConverter.GetBytes(data).CopyTo(bytes, 40 + before.Length);
        audio.CopyTo(bytes, 44 + before.Length);
        for (var i = 0; i < tail; i++) bytes[^(i + 1)] = 0xEE;
        return bytes;
    }
    var list = new byte[] { (byte)'L', (byte)'I', (byte)'S', (byte)'T', 4, 0, 0, 0, (byte)'I', (byte)'N', (byte)'F', (byte)'O' };
    var name = $"unpatched-{Guid.NewGuid():N}.wav";
    var path = Path.Combine(Path.GetTempPath(), name);
    int RepairedDirectories() => Directory.GetDirectories(Path.GetTempPath(), "hyperwhisper-assemblyai-*").Length;
    var directoriesBefore = RepairedDirectories();
    try
    {
        // Crash-interrupted recorder, piped ffmpeg with a LIST chunk and a torn last frame,
        // and a data length that runs past the end of the file.
        foreach (var (label, input, before) in new (string, byte[], byte[])[] {
            ("crash 36/0", Wave(36, 0, audio), []),
            ("ffmpeg pipe 0xFFFFFFFF", Wave(uint.MaxValue, uint.MaxValue, audio, list, tail: 1), list),
            ("past EOF", Wave(0, 1_000_000, audio), []),
            // The shared readers trust neither a zero nor a sub-frame length, whatever the RIFF size says.
            ("patched RIFF, data 0", Wave((uint)(36 + audio.Length), 0, audio), []),
            ("data under one frame", Wave(36, 1, audio), []),
            ("patched RIFF, data 0xFFFFFFFF", Wave((uint)(36 + audio.Length), uint.MaxValue, audio), []),
        })
        {
            File.WriteAllBytes(path, input);
            var handler = new RecordingHandler((_, _) =>
            {
                // While the upload runs, the copy sits in an owner-only folder (Unix temp is shared).
                if (!OperatingSystem.IsWindows())
                    foreach (var directory in Directory.GetDirectories(Path.GetTempPath(), "hyperwhisper-assemblyai-*"))
                        Assert.True(File.GetUnixFileMode(directory) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute), $"{label}: copy folder is owner-only");
                return Json("{\"text\":\"unpatched ok\"}");
            });
            using (var client = new HttpClient(handler))
            {
                var parameters = new uniffi.hyperwhisper_core.TranscribeParams("test-api-key", "dictation", "en", [], null, null,
                    path, "audio/wav", null, null, null, null, null, null, false);
                var transcript = await AssemblyAiDictation.TranscribeAsync(parameters, client, default);
                Assert.True(transcript.text == "unpatched ok", $"{label}: transcript");
            }
            var body = handler.LastBody!;
            var expected = Wave((uint)(36 + before.Length + audio.Length), (uint)audio.Length, audio, before);
            var start = body.AsSpan().IndexOf("RIFF"u8);
            Assert.True(start > 0 && body.AsSpan(start).StartsWith(expected), $"{label}: uploaded WAV is the corrected copy");
            Assert.True(body[start + expected.Length] != 0xEE, $"{label}: torn frame dropped");
            Assert.True(Encoding.UTF8.GetString(body).Contains($"filename={name}"), $"{label}: upload keeps the file name");
            Assert.True(File.ReadAllBytes(path).AsSpan().SequenceEqual(input), $"{label}: user file untouched");
            Assert.True(RepairedDirectories() == directoriesBefore, $"{label}: temp copy deleted");
        }
        // The corrected copy is deleted when the upload fails too.
        File.WriteAllBytes(path, Wave(36, 0, audio));
        var failing = new RecordingHandler((HttpRequestMessage _, CancellationToken _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("offline")));
        using (var service = new CloudTranscriptionService(failing, new StaticCredentials(), Sharing))
        {
            var result = await service.TranscribeAsync(new(CloudTranscriptionProvider.AssemblyAi, path, "dictation", Language: "en"));
            Assert.False(result.IsSuccess);
            Assert.True(failing.LastRequest is not null, "failed upload was attempted");
            Assert.True(RepairedDirectories() == directoriesBefore, "temp copy deleted after a failed upload");
        }
        // A temp folder that cannot be written is reported as such, not as an invalid recording.
        if (!OperatingSystem.IsWindows())
        {
            var tmpdir = Environment.GetEnvironmentVariable("TMPDIR");
            var handler = new RecordingHandler((HttpRequestMessage _, CancellationToken _) => Task.FromException<HttpResponseMessage>(new Exception("Upload without a copy")));
            using var service = new CloudTranscriptionService(handler, new StaticCredentials(), Sharing);
            Environment.SetEnvironmentVariable("TMPDIR", "/dev/null/no-temp/");
            CloudTranscriptionResult result;
            try { result = await service.TranscribeAsync(new(CloudTranscriptionProvider.AssemblyAi, path, "dictation", Language: "en")); }
            finally { Environment.SetEnvironmentVariable("TMPDIR", tmpdir); }
            Assert.True(result.Failure!.Message.Contains("could not prepare"), $"temp failure message: {result.Failure.Message}");
            Assert.True(handler.LastRequest is null, "no upload without a copy");
        }
        // Still refused before any request: an unpatched header with no audio, one over 120 s,
        // and a PATCHED header (RIFF matches the file) whose data length runs past the end.
        foreach (var (label, input, message) in new (string, byte[], string)[] {
            ("unpatched, no audio", Wave(36, 0, []), "valid PCM16 WAV"),
            ("unpatched, 1 byte", Wave(36, 0, [1]), "valid PCM16 WAV"),
            ("unpatched, over 120 s", Wave(uint.MaxValue, uint.MaxValue, new byte[(120 * 16_000 + 1) * 2]), "120"),
            ("patched RIFF, data past EOF", Wave((uint)(36 + audio.Length), (uint)audio.Length + 2, audio), "valid PCM16 WAV"),
        })
        {
            File.WriteAllBytes(path, input);
            var handler = new RecordingHandler((HttpRequestMessage _, CancellationToken _) => Task.FromException<HttpResponseMessage>(new Exception("Refused WAV reached HTTP")));
            using var service = new CloudTranscriptionService(handler, new StaticCredentials(), Sharing);
            var result = await service.TranscribeAsync(new(CloudTranscriptionProvider.AssemblyAi, path, "dictation", Language: "en"));
            Assert.True(result.Failure?.Code == CloudTranscriptionErrorCode.InvalidRequest, $"{label}: refused");
            Assert.True(result.Failure!.Message.Contains(message), $"{label}: message {result.Failure.Message}");
            Assert.True(handler.LastRequest is null, $"{label}: no request");
            Assert.True(RepairedDirectories() == directoriesBefore, $"{label}: no temp copy left");
        }
    }
    finally { File.Delete(path); }
}

// #3199: FLEURS English clips peak at -28 to -50 dBFS; the Parakeet daemon's VAD
// missed their openings and Qwen3 dropped 8 of 20 as silence until they were raised.
static Task TestQuietSpeechGainAsync()
{
    var dir = Path.Combine(Path.GetTempPath(), $"hw-3199-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    try
    {
        // A 1.5 s 220 Hz tone peaking at -46 dBFS (0.005), as 16-bit PCM and as 32-bit float.
        float[] Tone(float peak) => Enumerable.Range(0, 24_000).Select(i => peak * MathF.Sin(i * 2 * MathF.PI * 220 / 16_000)).ToArray();
        foreach (var isFloat in new[] { false, true })
        {
            foreach (var extensible in new[] { false, true })
            {
                var quiet = QuietWave(Path.Combine(dir, $"quiet-{isFloat}-{extensible}.wav"), Tone(0.005f), isFloat, extensible);
                var raised = QuietSpeechGain.WriteRaisedCopy(quiet, dir);
                Assert.NotNull(raised);
                Assert.True(File.Exists(quiet) && QuietWavePeak(quiet, isFloat) < 0.0051f); // the original is untouched
                var peak = QuietWavePeak(raised!, isFloat);
                Assert.True(peak > 0.87f && peak <= 0.892f);
                Assert.Equal(new FileInfo(quiet).Length, new FileInfo(raised!).Length);
                Assert.True(File.ReadAllBytes(quiet).AsSpan(0, extensible ? 68 : 44).SequenceEqual(File.ReadAllBytes(raised!).AsSpan(0, extensible ? 68 : 44)));
            }
        }
        // Loud enough already (-6 dBFS), digital silence, dither, a 24-bit file and a non-WAV: no copy.
        Assert.Equal<string?>(null, QuietSpeechGain.WriteRaisedCopy(QuietWave(Path.Combine(dir, "loud.wav"), Tone(0.5f), false, false), dir));
        Assert.Equal<string?>(null, QuietSpeechGain.WriteRaisedCopy(QuietWave(Path.Combine(dir, "zeros.wav"), new float[16_000], false, false), dir));
        Assert.Equal<string?>(null, QuietSpeechGain.WriteRaisedCopy(QuietWave(Path.Combine(dir, "dither.wav"), Tone(2f / 32768), false, false), dir));
        var pcm24 = QuietWave(Path.Combine(dir, "pcm24.wav"), Tone(0.005f), false, false);
        var bytes24 = File.ReadAllBytes(pcm24);
        BitConverter.GetBytes((ushort)24).CopyTo(bytes24, 34);
        File.WriteAllBytes(pcm24, bytes24);
        Assert.Equal<string?>(null, QuietSpeechGain.WriteRaisedCopy(pcm24, dir));
        File.WriteAllText(Path.Combine(dir, "text.wav"), "not a wave");
        Assert.Equal<string?>(null, QuietSpeechGain.WriteRaisedCopy(Path.Combine(dir, "text.wav"), dir));
        // Quiet sound with no voice is not raised: both models invent words on breath at
        // speech level. Hiss and breath-like bursts at -40 dBFS stay as they are.
        var noise = new Random(3199);
        float[] Hiss() => Enumerable.Range(0, 48_000).Select(_ => 0.01f * (float)(noise.NextDouble() * 2 - 1)).ToArray();
        float[] Breaths() => Enumerable.Range(0, 48_000).Select(i =>
            0.01f * (float)(noise.NextDouble() * 2 - 1) * MathF.Pow(MathF.Sin(MathF.PI * (i % 16_000) / 16_000f), 2)).ToArray();
        Assert.Equal<string?>(null, QuietSpeechGain.WriteRaisedCopy(QuietWave(Path.Combine(dir, "hiss.wav"), Hiss(), false, false), dir));
        Assert.Equal<string?>(null, QuietSpeechGain.WriteRaisedCopy(QuietWave(Path.Combine(dir, "breaths.wav"), Breaths(), true, false), dir));
        Assert.False(QuietSpeechGain.HasVoicedSound(Breaths(), 16_000));
        Assert.True(QuietSpeechGain.HasVoicedSound(Tone(0.005f), 16_000));
        // 48 kHz: the same 220 Hz tone, three times as many samples, is still voiced.
        Assert.True(QuietSpeechGain.HasVoicedSound(Enumerable.Range(0, 72_000).Select(i => 0.005f * MathF.Sin(i * 2 * MathF.PI * 220 / 48_000)).ToArray(), 48_000));
        Assert.False(QuietSpeechGain.HasVoicedSound(Tone(0.005f)[..4_000], 16_000)); // 0.25 s is under the 0.5 s needed
        // Stereo, silent left and the voice on the right: the daemon averages the channels, so this does too.
        var rightOnly = Tone(0.005f).SelectMany(v => new[] { 0f, v }).ToArray();
        var stereo = QuietWave(Path.Combine(dir, "stereo.wav"), rightOnly, false, false);
        var stereoBytes = File.ReadAllBytes(stereo);
        BitConverter.GetBytes((ushort)2).CopyTo(stereoBytes, 22);
        BitConverter.GetBytes(16_000u * 4).CopyTo(stereoBytes, 28);
        BitConverter.GetBytes((ushort)4).CopyTo(stereoBytes, 32);
        File.WriteAllBytes(stereo, stereoBytes);
        Assert.NotNull(QuietSpeechGain.WriteRaisedCopy(stereo, dir));
        // The gain rule: capped at 60 dB, never under the silence floor or over -20 dBFS.
        Assert.Equal(1f, QuietSpeechGain.GainFor(0f));
        Assert.Equal(1f, QuietSpeechGain.GainFor(float.NaN));
        Assert.Equal(1f, QuietSpeechGain.GainFor(QuietSpeechGain.QuietPeak));
        Assert.Equal(QuietSpeechGain.MaxGain, QuietSpeechGain.GainFor(QuietSpeechGain.SilencePeak));
        Assert.True(Math.Abs(QuietSpeechGain.GainFor(0.01f) - 89.1f) < 0.01f);
    }
    finally
    {
        Directory.Delete(dir, recursive: true);
    }
    return Task.CompletedTask;
}

static string QuietWave(string path, float[] samples, bool isFloat, bool extensible)
{
    using var w = new BinaryWriter(File.Create(path));
    var bytesPer = isFloat ? 4 : 2;
    var fmtSize = extensible ? 40 : 16;
    w.Write("RIFF"u8); w.Write((uint)(4 + 8 + fmtSize + 8 + samples.Length * bytesPer)); w.Write("WAVE"u8);
    w.Write("fmt "u8); w.Write((uint)fmtSize);
    w.Write((ushort)(extensible ? 0xFFFE : isFloat ? 3 : 1)); w.Write((ushort)1); w.Write(16_000u);
    w.Write((uint)(16_000 * bytesPer)); w.Write((ushort)bytesPer); w.Write((ushort)(bytesPer * 8));
    if (extensible)
    {
        w.Write((ushort)22); w.Write((ushort)(bytesPer * 8)); w.Write(4u);
        w.Write((ushort)(isFloat ? 3 : 1)); w.Write(new byte[] { 0, 0, 0, 0, 0x10, 0, 0x80, 0, 0, 0xAA, 0, 0x38, 0x9B, 0x71 });
    }
    w.Write("data"u8); w.Write((uint)(samples.Length * bytesPer));
    foreach (var s in samples)
    {
        if (isFloat) w.Write(s); else w.Write((short)Math.Round(s * 32767));
    }
    return path;
}

static float QuietWavePeak(string path, bool isFloat)
{
    var b = File.ReadAllBytes(path);
    var start = b.AsSpan().IndexOf("data"u8) + 8;
    float peak = 0;
    for (var i = start; i < b.Length; i += isFloat ? 4 : 2)
        peak = Math.Max(peak, Math.Abs(isFloat ? BitConverter.ToSingle(b, i) : BitConverter.ToInt16(b, i) / 32768f));
    return peak;
}

sealed record ProviderCase(
    CloudTranscriptionProvider Provider,
    string Model,
    string Response,
    string Expected,
    bool UsesLicense = false);

sealed record MultiStepCase(
    CloudTranscriptionProvider Provider,
    string Model,
    IReadOnlyList<HttpResponseMessage> Responses,
    string Expected,
    int ExpectedAttempts);

sealed class StaticCredentials(string apiKey = "test-api-key") : ICloudCredentialSource
{
    public ValueTask<CloudCredential?> GetCredentialAsync(
        CloudTranscriptionProvider provider,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<CloudCredential?>(new CloudCredential(apiKey, "test-license-key", "test-device"));
    }
}

/// <summary>A device identity and nothing else: no API key, no account key.</summary>
sealed class FixedCredentials(CloudCredential credential) : ICloudCredentialSource
{
    public ValueTask<CloudCredential?> GetCredentialAsync(
        CloudTranscriptionProvider provider,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult<CloudCredential?>(credential);
}

sealed class NoAccountKeyCredentials : ICloudCredentialSource
{
    public ValueTask<CloudCredential?> GetCredentialAsync(
        CloudTranscriptionProvider provider,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult<CloudCredential?>(new CloudCredential(null, null, "test-device"));
}

sealed class ImmediateDelay : ICloudTranscriptionDelay
{
    public List<TimeSpan> Delays { get; } = [];

    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Delays.Add(delay);
        return Task.CompletedTask;
    }
}

sealed class RecordingObserver : ICloudTranscriptionObserver
{
    public List<CloudTranscriptionEvent> Events { get; } = [];
    public void OnEvent(CloudTranscriptionEvent value) => Events.Add(value);
}

sealed class RecordingHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _response;

    public RecordingHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> response)
        : this((request, token) => Task.FromResult(response(request, token)))
    {
    }

    public RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response)
    {
        _response = response;
    }

    public HttpRequestMessage? LastRequest { get; private set; }
    public int LastBodyLength { get; private set; }
    public byte[]? LastBody { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        LastRequest = new HttpRequestMessage(request.Method, request.RequestUri)
        {
            Version = request.Version,
            VersionPolicy = request.VersionPolicy,
        };
        foreach (var header in request.Headers)
        {
            LastRequest.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        LastBody = request.Content is null
            ? null
            : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        LastBodyLength = LastBody?.Length ?? 0;
        return await _response(request, cancellationToken);
    }
}

sealed class QueueHandler(IEnumerable<HttpResponseMessage> responses) : HttpMessageHandler
{
    private readonly Queue<HttpResponseMessage> _responses = new(responses);
    public int Remaining => _responses.Count;

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_responses.Count == 0)
        {
            throw new InvalidOperationException($"Unexpected request: {request.Method}");
        }
        return Task.FromResult(_responses.Dequeue());
    }
}

static class Assert
{
    public static void True(bool value)
    {
        if (!value) throw new InvalidOperationException("Expected true.");
    }

    public static void True(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    public static void False(bool value) => True(!value);

    public static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
    }

    public static void NotNull(object? value)
    {
        if (value is null) throw new InvalidOperationException("Expected non-null value.");
    }

    public static void Throws<TException>(Action action)
        where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }

    public static void DoesNotContain(string value, string actual)
    {
        if (actual.Contains(value, StringComparison.Ordinal))
            throw new InvalidOperationException($"Unexpected sensitive value '{value}'.");
    }
}

