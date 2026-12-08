using System.Text;
using System.Text.Json;
using HyperWhisper.Data.Entities;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.SharedCore;
using HyperWhisper.SpeechOutput;
using HyperWhisper.TranscriptionRouting;
using HyperWhisper.LiveStreaming;
using HyperWhisper.ModelManagement;

var root = Path.Combine(Path.GetTempPath(), "hyperwhisper-routing-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    await TestRouterAsync(root);
    await TestCloudAccountRequiredAsync(root);
    await TestLocalVocabularyAsync(root);
    await TestParakeetProtocolAsync(root);
    await TestParakeetCancellationAsync(root);
    TestParakeetResponseTimeoutFormula();
    TestWaveFileDuration(root);
    await TestParakeetScaledResponseTimeoutAsync(root);
    await TestParakeetDisposeBoundedByFloorAsync(root);
    await TestParakeetPrewarmAsync(root);
    await TestParakeetLoadActivityAsync(root);
    await TestParakeetLiveProtocolAsync(root);
    TestCredentials();
    TestDefaultModelVectors();
    Console.WriteLine("HyperWhisper.TranscriptionRouting tests passed.");
    return 0;
}
finally
{
    try { Directory.Delete(root, recursive: true); } catch { }
}

static async Task TestParakeetLiveProtocolAsync(string root)
{
    var executable = Path.Combine(root, "parakeet-live-engine");
    await File.WriteAllBytesAsync(executable, [1]);
    var models = Path.Combine(root, "live-models");
    var model = PortableModelCatalog.Parakeet.Single(value => value.Id == "parakeet-v3");
    var modelDirectory = Path.Combine(models, "Parakeet", model.StorageName);
    Directory.CreateDirectory(modelDirectory);
    foreach (var artifact in model.Artifacts)
    {
        var path = Path.Combine(modelDirectory, artifact.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, [1]);
    }
    var process = new FakeProcess(string.Join('\n',
        "{\"status\":\"ready\",\"provider\":\"cpu\"}",
        "{\"type\":\"started\"}",
        "{\"type\":\"transcript\",\"text\":\"private partial\",\"committed\":\"stable\"}",
        "{\"type\":\"transcript\",\"text\":\"stable final\",\"committed\":\"final\",\"is_final\":true}", ""));
    var sink = new RecordingLiveSink();
    var launcher = new RecordingLauncher(process);
    var transcriber = new ParakeetDaemonLiveTranscriber(
        new StaticRuntime(executable), launcher, models, sink,
        timeouts: new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(20)));
    var result = await transcriber.TranscribeAsync(new(
        LiveTranscriptionProvider.ParakeetLocal, Language: "en", Model: "parakeet-v3"),
        OneChunk([1, 0, 2, 0]));
    Assert(result.IsSuccess && result.Transcript == "stable final"
        && result.AudioChunksSent == 1 && result.MessagesReceived == 3,
        "local live daemon result mapping changed");
    Assert(sink.Updates.SequenceEqual(new[]
    {
        new LiveTranscriptUpdate("stable", true),
        new LiveTranscriptUpdate("private partial", false),
        new LiveTranscriptUpdate("final", true),
    }), "local live daemon did not distinguish committed and volatile updates");
    var lines = Encoding.UTF8.GetString(process.Input.ToArray())
        .Split('\n', StringSplitOptions.RemoveEmptyEntries);
    Assert(lines.Length == 3, "local live daemon request count changed");
    using var start = System.Text.Json.JsonDocument.Parse(lines[0]);
    using var audio = System.Text.Json.JsonDocument.Parse(lines[1]);
    using var finish = System.Text.Json.JsonDocument.Parse(lines[2]);
    Assert(start.RootElement.GetProperty("command").GetString() == "start"
        && audio.RootElement.GetProperty("command").GetString() == "audio"
        && Convert.FromBase64String(audio.RootElement.GetProperty("audio").GetString()!).SequenceEqual(new byte[] { 1, 0, 2, 0 })
        && finish.RootElement.GetProperty("command").GetString() == "finish",
        "local live daemon JSON protocol changed");
    Assert(process.Terminated, "local live daemon was not terminated after graceful finish");
}

static async IAsyncEnumerable<ReadOnlyMemory<byte>> OneChunk(byte[] value)
{
    yield return value;
    await Task.CompletedTask;
}

static async Task TestCloudAccountRequiredAsync(string root)
{
    // Issue #1487 (review R2-1): no account key on a HyperWhisper Cloud mode
    // keeps its own code through the router, so the Local API answers
    // MISSING_API_KEY on /transcribe as it does on /post-process. A provider's
    // 401 stays BackendUnavailable.
    var audio = Path.Combine(root, "account.wav");
    await File.WriteAllBytesAsync(audio, [1]);
    var mode = new Mode { ProviderType = "cloud", CloudProvider = "hyperwhisper", CloudAccuracyTier = "deepgramNova3" };
    foreach (var (cloudCode, expected) in new[]
    {
        (CloudTranscriptionErrorCode.CloudAccountRequired, PortableTranscriptionErrorCode.CloudAccountRequired),
        (CloudTranscriptionErrorCode.Unauthorized, PortableTranscriptionErrorCode.BackendUnavailable),
    })
    {
        using var router = new ModeAwareTranscriptionRouter(
            new FakeTranscriber("whisper", available: false),
            new FakeTranscriber("parakeet", available: false),
            new FailingCloud(cloudCode));
        var result = await router.TranscribeAsync(audio, new TranscriptionWorkflowRequest(SelectedMode: mode));
        Assert(result.Failure?.Code == expected, $"{cloudCode} routed to {result.Failure?.Code}, expected {expected}");
    }
}

static async Task TestRouterAsync(string root)
{
    var audio = Path.Combine(root, "router.wav");
    await File.WriteAllBytesAsync(audio, [1]);
    var whisper = new FakeTranscriber("whisper", available: false);
    var parakeet = new FakeTranscriber("parakeet", available: false);
    var cloud = new RecordingCloud();
    using var router = new ModeAwareTranscriptionRouter(whisper, parakeet, cloud);

    var localMode = new Mode { ProviderType = "local", LocalEngine = "parakeet", LocalParakeetModel = "parakeet-v3" };
    var local = await router.TranscribeAsync(audio, new TranscriptionWorkflowRequest("fr", SelectedMode: localMode));
    Assert(local.Provider == "parakeet" && parakeet.LastRequest?.SelectedMode == localMode,
        "router did not preserve the selected mode for Parakeet");

    // Issue #1709: a Cloud mode with no stored provider (POST /modes may omit it,
    // older builds stored null) runs on HyperWhisper Cloud, exactly like an
    // explicit "hyperwhisper" mode. It used to fail here as "not supported".
    var explicitCloud = new Mode { ProviderType = "cloud", CloudProvider = "hyperwhisper", CloudAccuracyTier = "elevenLabsScribeV2" };
    var explicitResult = await router.TranscribeAsync(audio, new TranscriptionWorkflowRequest("en", SelectedMode: explicitCloud));
    var explicitRequest = cloud.LastRequest!;
    Assert(explicitResult.IsSuccess && explicitRequest.Provider == CloudTranscriptionProvider.HyperWhisperCloud,
        "an explicit hyperwhisper mode no longer routes to HyperWhisper Cloud");
    foreach (var blank in new string?[] { null, "", "   " })
    {
        var blankMode = new Mode { ProviderType = "cloud", CloudProvider = blank, CloudAccuracyTier = "elevenLabsScribeV2" };
        var blankResult = await router.TranscribeAsync(audio, new TranscriptionWorkflowRequest("en", SelectedMode: blankMode));
        var label = blank is null ? "<null>" : $"'{blank}'";
        Assert(blankResult.IsSuccess, $"a cloud mode with cloudProvider {label} failed: {blankResult.Failure?.Message}");
        Assert(cloud.LastRequest!.Provider == CloudTranscriptionProvider.HyperWhisperCloud,
            $"a cloud mode with cloudProvider {label} routed to {cloud.LastRequest.Provider}, not HyperWhisper Cloud");
        Assert(cloud.LastRequest.Model == explicitRequest.Model
            && cloud.LastRequest.RoutedModel == explicitRequest.RoutedModel
            && cloud.LastRequest.RoutedProvider == explicitRequest.RoutedProvider,
            $"a cloud mode with cloudProvider {label} dispatched differently from an explicit hyperwhisper mode");
        Assert(blankMode.CloudProvider == blank, "routing must not rewrite the stored provider");
    }

    foreach (var providerId in new[]
    {
        "openai", "groq", "elevenlabs", "mistral", "grok", "deepgram",
        "assemblyai", "soniox", "gemini", "geminiTranscribe", "geminitranscribe",
        "gemini-transcribe", "microsoftAzureSpeech",
        "googleSpeech", "hyperwhisper", "meta", "META",
    })
    {
        var mode = new Mode
        {
            ProviderType = "cloud",
            CloudProvider = providerId,
            CloudTranscriptionModel = "selected-model",
            // Deliberately the RETIRED tier id. Catalog v8 replaced googleChirp3
            // with geminiTranscribe, and this is the .NET read path that has to
            // migrate it — the assertion below pins the routed provider/model so
            // a missing `migrateFrom` alias (which would silently fall back to
            // Deepgram) fails here instead of on a user's bill.
            CloudAccuracyTier = "googleChirp3",
            CloudTranscriptionDomain = "medical",
            GeminiCustomPrompt = "verbatim prompt",
            CustomVocabulary = ["Ray", "Ray", " Codex ", "Rust<script>", "multi\n  word", "   "],
        };
        var result = await router.TranscribeAsync(
            audio, new TranscriptionWorkflowRequest("auto", SelectedMode: mode, Vocabulary: ["Global", "Ray"]));
        var mapped = cloud.LastRequest!;
        Assert(result.IsSuccess && result.Provider!.Contains("upstream", StringComparison.Ordinal),
            $"{providerId} did not preserve provider attribution");
        Assert(mapped.Model == (providerId == "hyperwhisper" ? "" : "selected-model"),
            $"{providerId} model mapping changed");
        // Request vocabulary first, then the mode's, through the shared core:
        // trimmed, angle brackets stripped, whitespace runs collapsed, empties
        // dropped, de-duplicated case-insensitively keeping first-seen casing.
        Assert(mapped.Language is null
            && mapped.Vocabulary!.SequenceEqual(["Global", "Ray", "Codex", "Rustscript", "multi word"]),
            $"{providerId} language/vocabulary mapping changed");
        if (providerId == "gemini") Assert(mapped.Prompt == "verbatim prompt", "Gemini prompt was dropped");
        // BYOK Gemini 3.5 Transcribe. Every persisted spelling — Windows writes
        // camelCase, macOS lowercase, the catalog uses the hyphenated form — has
        // to land on its OWN provider. Failing the map is not a fallback: the
        // router returns InvalidRequest and the dictation never reaches a
        // provider at all, which is what shipped.
        if (providerId.Contains("ranscribe", StringComparison.Ordinal))
            Assert(mapped.Provider == CloudTranscriptionProvider.GeminiTranscribe,
                $"cloud provider id '{providerId}' mapped to {mapped.Provider}, not GeminiTranscribe");
        if (providerId == "hyperwhisper")
            Assert(mapped.RoutedProvider == "gemini-transcribe"
                && mapped.RoutedModel == "gemini-3.5-transcribe"
                && mapped.RoutedDomain == "medical",
                "HyperWhisper routed tier/model/domain mapping changed: the retired "
                    + $"googleChirp3 tier routed to '{mapped.RoutedProvider}'/'{mapped.RoutedModel}'");
    }

    // --- Catalog v8 migration proof: googleChirp3 -> geminiTranscribe ---------
    //
    // Chirp 3 lost its catalog entry; `geminiTranscribe` took Google's cloud-tier
    // slot and carries every Chirp spelling in its `migrateFrom` list. This route
    // is the one that turns a persisted tier into the X-STT-Provider header, and
    // `SharedCoreBridge.CloudSttProvider` returns null for an id with no entry —
    // at which point `BuildCloudRequest` falls back to the literal "deepgram".
    // So a dropped alias does not throw, it silently bills a Google user as
    // Deepgram. Pin every spelling, and pin the failure mode by name.
    foreach (var legacyTier in new[]
    {
        "googleChirp3", "googlechirp3", "GOOGLECHIRP3", "  googleChirp3  ",
        "googlespeech", "googleSpeech", "chirp", "google-chirp", "googlechirp", "chirp_3",
    })
    {
        var legacyMode = new Mode
        {
            ProviderType = "cloud",
            CloudProvider = "hyperwhisper",
            // A pre-v8 client also persisted Chirp's model id alongside the tier.
            // It is not a model of the new tier, so the router must fall back to
            // the tier default rather than forward a model the backend will 400 on.
            CloudTranscriptionModel = "chirp_3",
            CloudAccuracyTier = legacyTier,
        };
        await router.TranscribeAsync(audio, new TranscriptionWorkflowRequest(SelectedMode: legacyMode));
        var routed = cloud.LastRequest!;
        Assert(routed.RoutedProvider != "deepgram",
            $"legacy tier '{legacyTier}' fell through to Deepgram — the documented silent-failure "
                + "mode. Its `migrateFrom` alias is missing from the geminiTranscribe catalog entry.");
        Assert(routed.RoutedProvider == "gemini-transcribe",
            $"legacy tier '{legacyTier}' routed to '{routed.RoutedProvider}', not 'gemini-transcribe'.");
        Assert(routed.RoutedModel == "gemini-3.5-transcribe",
            $"legacy tier '{legacyTier}' kept model '{routed.RoutedModel}'; chirp_3 is not a model "
                + "of geminiTranscribe, so the tier default must win.");
    }

    // --- HyperWhisper Cloud must carry a base URL -----------------------------
    //
    // Every other cloud provider has a fixed host baked into hw-net. Ours does
    // not: `hyperwhisper_cloud.rs` reads `params.base_url` and returns
    // BadRequest{status:0,"HyperWhisper Cloud requires base_url"} when it is
    // empty, BEFORE any I/O. That surfaces to the user as
    // "The provider rejected the transcription request. / workflow.invalidrequest",
    // which reads like a backend fault and is not one — no request ever leaves
    // the process. Linux is the only head that transcribes through this router,
    // and all six of its seeded modes are HyperWhisper Cloud modes, so dropping
    // this line means a default Linux install can never transcribe at all.
    {
        var cloudMode = new Mode
        {
            ProviderType = "cloud",
            CloudProvider = "hyperwhisper",
            CloudAccuracyTier = "elevenLabsScribeV2",
        };
        await router.TranscribeAsync(audio, new TranscriptionWorkflowRequest(SelectedMode: cloudMode));
        Assert(!string.IsNullOrWhiteSpace(cloud.LastRequest!.BaseUrl),
            "HyperWhisper Cloud request carried no BaseUrl. hw-net rejects that locally with "
                + "`workflow.invalidrequest` and no request is ever sent.");
    }

    // The same canonicalisation, one layer down, on the bridge the Mode editor
    // and the Local API both call. Asserted separately so a regression names the
    // layer that broke rather than only the route that noticed.
    foreach (var legacyTier in new[] { "googleChirp3", "chirp_3", "google-chirp", "googlechirp3" })
    {
        Assert(SharedCoreBridge.CanonicalCloudSttTier(legacyTier) == "geminiTranscribe",
            $"SharedCoreBridge.CanonicalCloudSttTier('{legacyTier}') did not resolve to geminiTranscribe.");
    }

    // And the retired id must not have come back as a catalog entry: an entry
    // would win the canonical match ahead of the alias table and strand the user
    // on a tier with no models and no credits/min.
    Assert(SharedCoreBridge.CloudSttProvider("googleChirp3") is null,
        "googleChirp3 is a catalog entry again; it would shadow the geminiTranscribe migrateFrom alias.");

    var metaMode = new Mode
    {
        ProviderType = "cloud",
        CloudProvider = "hyperwhisper",
        CloudAccuracyTier = "metaMuse",
        CloudTranscriptionModel = "muse-voice-transcribe-1.0",
    };
    await router.TranscribeAsync(audio, new TranscriptionWorkflowRequest(SelectedMode: metaMode));
    Assert(cloud.LastRequest is
        {
            RoutedProvider: "meta",
            RoutedModel: "muse-voice-transcribe-1.0",
        }, "Meta Muse tier did not route through the Meta provider and exact model id");

    var directMetaMode = new Mode
    {
        ProviderType = "cloud",
        CloudProvider = "meta",
    };
    await router.TranscribeAsync(audio, new TranscriptionWorkflowRequest(SelectedMode: directMetaMode));
    Assert(cloud.LastRequest is
        {
            Provider: CloudTranscriptionProvider.Meta,
            Model: "muse-voice-transcribe-1.0",
            RoutedProvider: null,
            RoutedModel: null,
        }, "direct Meta did not stay separate from HyperWhisper Cloud or use the exact default model");

    var dictationMode = new Mode { ProviderType = "cloud", CloudProvider = "hyperwhisper", CloudAccuracyTier = "assemblyAI", CloudTranscriptionModel = "dictation", Language = "ja" };
    await router.TranscribeAsync(audio, new TranscriptionWorkflowRequest(SelectedMode: dictationMode));
    Assert(cloud.LastRequest is { Provider: CloudTranscriptionProvider.HyperWhisperCloud, RoutedProvider: "assemblyai", RoutedModel: "dictation", Language: "ja", RoutedDomain: null }, "Dictation must travel as X-STT-Model through the cloud route");
    dictationMode.CloudProvider = "assemblyai";
    await router.TranscribeAsync(audio, new TranscriptionWorkflowRequest(SelectedMode: dictationMode));
    Assert(cloud.LastRequest is { Provider: CloudTranscriptionProvider.AssemblyAi, Model: "dictation", RoutedModel: null }, "BYOK Dictation must retain its vendor model");
    Assert(SharedCoreBridge.CloudSttDefaultModel("assemblyAI") == "universal-3-5-pro", "Dictation changed the AssemblyAI default");
    Assert(SharedCoreBridge.CloudSttDictationModels("assemblyAI").Contains("dictation"), "Linux cloud picker lacks Dictation");

    // AZURE MAI — a standalone `microsoftazurespeech` mode is not a BYOK mode.
    // It terminates at the same HW Cloud /transcribe proxy, where the model is
    // `X-STT-Model`, built by hw-net from `routed_model` and never from `model`.
    // A null RoutedModel let the backend apply its own default, so a mode pinned
    // to 1.5 transcribed AND billed as mai-transcribe-2.
    var azurePinnedMode = new Mode
    {
        ProviderType = "cloud",
        CloudProvider = "microsoftazurespeech",
        CloudTranscriptionModel = "mai-transcribe-1.5",
    };
    await router.TranscribeAsync(audio, new TranscriptionWorkflowRequest(SelectedMode: azurePinnedMode));
    Assert(cloud.LastRequest is
        {
            Provider: CloudTranscriptionProvider.AzureMai,
            RoutedModel: "mai-transcribe-1.5",
        }, "an Azure MAI mode pinned to 1.5 did not carry that model as the routed (X-STT-Model) value");

    // A model id that is not one of this entry's pre-recorded models — a stale
    // save, a BYOK id left in the shared field — degrades to the catalog default
    // instead of being forwarded into a backend 400.
    var azureStaleMode = new Mode
    {
        ProviderType = "cloud",
        CloudProvider = "microsoftazurespeech",
        CloudTranscriptionModel = "whisper-1",
    };
    await router.TranscribeAsync(audio, new TranscriptionWorkflowRequest(SelectedMode: azureStaleMode));
    Assert(cloud.LastRequest!.RoutedModel == SharedCoreBridge.CloudSttDefaultModel("azureMaiTranscribe"),
        $"a stale Azure MAI model id routed as '{cloud.LastRequest.RoutedModel}' instead of the catalog default");

    // BYOK providers must NOT gain a routed model: their model travels in their
    // own request body, and a routed value would become a stray X-STT-Model.
    var byokOpenAiMode = new Mode
    {
        ProviderType = "cloud",
        CloudProvider = "openai",
        CloudTranscriptionModel = "whisper-1",
    };
    await router.TranscribeAsync(audio, new TranscriptionWorkflowRequest(SelectedMode: byokOpenAiMode));
    Assert(cloud.LastRequest is { Model: "whisper-1", RoutedModel: null },
        "a BYOK OpenAI mode gained a routed model");

    // This route's own 1000-term cap, kept out of the shared core deliberately:
    // the live-streaming router caps at 100 and neither may drift onto the other.
    var cappedMode = new Mode
    {
        ProviderType = "cloud",
        CloudProvider = "openai",
        CustomVocabulary = [.. Enumerable.Range(0, 1200).Select(index => $"term{index}")],
    };
    await router.TranscribeAsync(audio, new TranscriptionWorkflowRequest(SelectedMode: cappedMode));
    Assert(cloud.LastRequest!.Vocabulary!.Count == 1000
        && cloud.LastRequest.Vocabulary[999] == "term999",
        "the 1000-term cloud vocabulary cap changed");

    var assemblyMode = new Mode { ProviderType = "cloud", CloudProvider = "assemblyai", CloudTranscriptionModel = null };
    await router.TranscribeAsync(audio, new TranscriptionWorkflowRequest(SelectedMode: assemblyMode));
    Assert(cloud.LastRequest?.Model == "universal-3-5-pro",
        "AssemblyAI default drifted from the authoritative shared catalog");
    Assert(router.Capability.IsAvailable,
        "cloud-only routing was blocked by unavailable local models");

    var unsupported = await router.TranscribeAsync(audio, new TranscriptionWorkflowRequest(
        SelectedMode: new Mode { ProviderType = "cloud", CloudProvider = "unknown" }));
    Assert(unsupported.Failure?.Code == PortableTranscriptionErrorCode.InvalidRequest,
        "unsupported cloud provider did not fail structurally");
}

// The on-device vocabulary step on the router's LOCAL branch. Issue #283
// added a phonetic pass (parakeet only) and an unanchored substring pass (every
// local engine). Issue #1622 dropped the substring pass: it matched inside
// words, and SpeechOutputProcessor's \b pass ran every replacement row again
// afterwards. The router now returns the engine's own text, and the phonetic
// pass is a separate call TranscriptionWorkflow makes AFTER it keeps that text
// as the raw transcript. A cloud transcription sees neither.
static async Task TestLocalVocabularyAsync(string root)
{
    var audio = Path.Combine(root, "vocabulary.wav");
    await File.WriteAllBytesAsync(audio, [1]);

    var parakeetMode = new Mode { ProviderType = "local", LocalEngine = "parakeet", LocalParakeetModel = "parakeet-v3" };
    var whisperMode = new Mode { ProviderType = "local", LocalEngine = "whisper" };

    async Task<(string Engine, string Corrected)> Transcribe(string spoken, Mode mode, TranscriptionWorkflowRequest request)
    {
        using var router = new ModeAwareTranscriptionRouter(
            new FakeTranscriber("whisper", available: false, text: spoken),
            new FakeTranscriber("parakeet", available: false, text: spoken),
            new RecordingCloud());
        var routed = request with { SelectedMode = mode };
        var result = await router.TranscribeAsync(audio, routed);
        Assert(result.IsSuccess, "the local route failed");
        return (result.Text!, router.ApplyLocalVocabularyCorrection(result.Text!, routed));
    }

    // The router never changes the engine's text, for any engine or row.
    var everything = new TranscriptionWorkflowRequest(
        Vocabulary: ["Whisper", "fox", "art"],
        VocabularyReplacements:
        [
            new PortableVocabularyReplacement("fox", "fox terrier"),
            new PortableVocabularyReplacement("art", "ART"),
        ]);
    foreach (var mode in new[] { parakeetMode, whisperMode })
    {
        var routed = await Transcribe("hyper wisper fox quarterly art", mode, everything);
        Assert(routed.Engine == "hyper wisper fox quarterly art",
            "the router changed the engine's text before the raw transcript was kept");
    }

    var whisperWord = new TranscriptionWorkflowRequest(Vocabulary: ["Whisper"]);
    Assert((await Transcribe("hyper wisper", parakeetMode, whisperWord)).Corrected == "hyper Whisper",
        "the phonetic pass did not correct a Parakeet misrecognition");
    // whisper.cpp is this head's equivalent of the macOS providers that skip
    // the phonetic pass, so a misrecognition stays as spoken.
    Assert((await Transcribe("hyper wisper", whisperMode, whisperWord)).Corrected == "hyper wisper",
        "the phonetic pass ran for an engine that must not get it");

    // A replacement row is never applied here: the \b pass in
    // SpeechOutputProcessor is its only place. No inside-word match, no swap.
    var swaps = new TranscriptionWorkflowRequest(
        Vocabulary: ["fox", "art", "cafe", "Whisper"],
        VocabularyReplacements:
        [
            new PortableVocabularyReplacement("fox", "fox terrier"),
            new PortableVocabularyReplacement("art", "ART"),
            new PortableVocabularyReplacement("cafe", "Coffee House"),
            new PortableVocabularyReplacement("Whisper", "Dictation"),
        ]);
    foreach (var mode in new[] { parakeetMode, whisperMode })
    {
        foreach (var spoken in new[] { "the quick brown fox jumps", "the quarterly report", "Zoë went to the Café today", "hyper Whisper" })
            Assert((await Transcribe(spoken, mode, swaps)).Corrected == spoken,
                $"the local vocabulary step applied a replacement row to '{spoken}'");
    }
    // A word with a replacement never reaches the phonetic matcher either.
    Assert((await Transcribe("hyper wisper", parakeetMode, swaps)).Corrected == "hyper wisper",
        "a replacement-bearing row reached the phonetic matcher");

    Assert((await Transcribe("hyper wisper", parakeetMode, new TranscriptionWorkflowRequest())).Corrected == "hyper wisper",
        "an empty vocabulary changed the text");

    // The cloud branch runs no local vocabulary step on any platform.
    using var cloudRouter = new ModeAwareTranscriptionRouter(
        new FakeTranscriber("whisper", available: false),
        new FakeTranscriber("parakeet", available: false),
        new RecordingCloud());
    var cloudMode = new Mode { ProviderType = "cloud", CloudProvider = "openai", CloudTranscriptionModel = "m" };
    var cloudRequest = new TranscriptionWorkflowRequest(Vocabulary: ["Cloud"], SelectedMode: cloudMode);
    var cloudResult = await cloudRouter.TranscribeAsync(audio, cloudRequest);
    Assert(cloudResult.Text == "cloud words", "a cloud transcription reached the local vocabulary step");
    Assert(cloudRouter.ApplyLocalVocabularyCorrection("cloud wurds", cloudRequest) == "cloud wurds",
        "the local vocabulary step ran for a cloud mode");
}

static async Task TestParakeetProtocolAsync(string root)
{
    var executable = Path.Combine(root, "parakeet-engine");
    await File.WriteAllBytesAsync(executable, [1]);
    var models = Path.Combine(root, "models");
    Directory.CreateDirectory(Path.Combine(models, "Parakeet", "parakeet-v2"));
    var incompleteLauncher = new RecordingLauncher(new FakeProcess(""));
    using (var incomplete = new ParakeetDaemonTranscriber(
        new StaticRuntime(executable), incompleteLauncher, models))
    {
        var unavailable = await incomplete.TranscribeAsync(executable, new TranscriptionWorkflowRequest(
            SelectedMode: new Mode { LocalEngine = "parakeet", LocalParakeetModel = "parakeet-v2" }));
        Assert(unavailable.Failure?.Code == PortableTranscriptionErrorCode.BackendUnavailable
            && incompleteLauncher.Request is null,
            "an incomplete Parakeet model directory was treated as installed");
    }
    var modelDirectory = Path.Combine(models, "Parakeet", "parakeet-v3");
    Directory.CreateDirectory(modelDirectory);
    foreach (var file in new[] { "encoder.int8.onnx", "decoder.int8.onnx", "joiner.int8.onnx", "tokens.txt" })
        await File.WriteAllBytesAsync(Path.Combine(modelDirectory, file), [1]);
    var audio = Path.Combine(root, "audio ' quoted.wav");
    await File.WriteAllBytesAsync(audio, [1]);
    var process = new FakeProcess(
        "{\"status\":\"ready\",\"provider\":\"cpu\"}\n{\"text\":\"daemon words\",\"duration_ms\":2}\n");
    var launcher = new RecordingLauncher(process);
    using (var service = new ParakeetDaemonTranscriber(
        new StaticRuntime(executable), launcher, models,
        timeouts: new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(20))))
    {
        var mode = new Mode { LocalEngine = "parakeet", LocalParakeetModel = "parakeet-v3", Language = "ja" };
        var result = await service.TranscribeAsync(audio, new TranscriptionWorkflowRequest(SelectedMode: mode));
        Assert(result.IsSuccess && result.Text == "daemon words" && result.Provider == "Parakeet parakeet-v3 (cpu)",
            "Parakeet success/provenance mapping changed");
        Assert(launcher.Request!.Arguments.SequenceEqual(new[]
        {
            "--model", Path.Combine(models, "Parakeet", "parakeet-v3"),
            "--language", "ja",
            "--engine", "nemo_transducer",
        }), "Parakeet daemon arguments changed or became shell-composed");
    }
    var lines = Encoding.UTF8.GetString(process.Input.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
    Assert(lines.Length == 2 && lines[1] == "{\"command\":\"quit\"}", "Parakeet quit protocol changed");
    using var request = System.Text.Json.JsonDocument.Parse(lines[0]);
    Assert(request.RootElement.GetProperty("audio_path").GetString() == Path.GetFullPath(audio),
        "Parakeet audio path was not JSON encoded exactly");
}

static async Task TestParakeetCancellationAsync(string root)
{
    var executable = Path.Combine(root, "parakeet-cancel-engine");
    await File.WriteAllBytesAsync(executable, [1]);
    var models = Path.Combine(root, "cancel-models");
    var qwenDirectory = Path.Combine(models, "Parakeet", "qwen3-asr-0.6b");
    Directory.CreateDirectory(Path.Combine(qwenDirectory, "tokenizer"));
    foreach (var file in new[] { "conv_frontend.int8.onnx", "encoder.int8.onnx", "decoder.int8.onnx" })
        await File.WriteAllBytesAsync(Path.Combine(qwenDirectory, file), [1]);
    await File.WriteAllBytesAsync(Path.Combine(qwenDirectory, "tokenizer", "tokenizer.json"), [1]);
    var audio = Path.Combine(root, "cancel.wav");
    await File.WriteAllBytesAsync(audio, [1]);
    var process = new FakeProcess("{\"status\":\"ready\",\"provider\":\"cpu\"}\n", blockAfterContent: true);
    using var service = new ParakeetDaemonTranscriber(
        new StaticRuntime(executable), new RecordingLauncher(process), models,
        timeouts: new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(20)));
    using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
    var result = await service.TranscribeAsync(audio, new TranscriptionWorkflowRequest(
        SelectedMode: new Mode { LocalEngine = "parakeet", LocalParakeetModel = "qwen3-asr-0.6b" }), cancellation.Token);
    Assert(result.Failure?.Code == PortableTranscriptionErrorCode.Cancelled && process.Terminated,
        "Parakeet cancellation did not terminate the daemon process tree structurally");
}

// #1569: the daemon answers once per whole-file request, so the wait must grow with
// the audio. Pinned against literals, not a second call to the formula.
static void TestParakeetResponseTimeoutFormula()
{
    var floor = ParakeetDaemonTimeouts.Default.Transcription;
    Assert(floor == TimeSpan.FromSeconds(180), "the Parakeet response floor is no longer 180 s");
    foreach (var unreadable in new double?[] { null, 0, -5, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        Assert(ParakeetDaemonTranscriber.ComputeResponseTimeout(floor, unreadable) == floor,
            $"an unreadable duration ({unreadable}) did not keep the 180 s floor");
    Assert(ParakeetDaemonTranscriber.ComputeResponseTimeout(floor, 1) == TimeSpan.FromSeconds(186),
        "a 1 s clip no longer gets the floor plus 6 s");
    var tenMinutes = ParakeetDaemonTranscriber.ComputeResponseTimeout(floor, 600);
    Assert(tenMinutes > floor && tenMinutes == TimeSpan.FromSeconds(3780),
        $"a 600 s file got {tenMinutes}, not floor + 600 * 6 s = 3780 s");
    Assert(ParakeetDaemonTranscriber.ComputeResponseTimeout(floor, 3600) == TimeSpan.FromSeconds(21780),
        "a one-hour file no longer gets floor + 3600 * 6 s");
    Assert(ParakeetDaemonTranscriber.ComputeResponseTimeout(floor, 1e12) == TimeSpan.FromHours(24),
        "a nonsense duration is not capped at 24 h");
    // An injected test floor scales the same way.
    Assert(ParakeetDaemonTranscriber.ComputeResponseTimeout(TimeSpan.FromMilliseconds(300), 60)
        == TimeSpan.FromMilliseconds(900), "an injected floor does not scale as floor + seconds * floor / 30");
}

static void TestWaveFileDuration(string root)
{
    var directory = Path.Combine(root, "wave-duration");
    Directory.CreateDirectory(directory);
    string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }
    static bool Near(double? value, double expected) => value is { } v && Math.Abs(v - expected) < 1e-9;

    // A canonical 16 kHz mono PCM16 file, as recordings and the ffmpeg import write it.
    var canonical = Write("canonical.wav", Wave(sampleRate: 16_000, dataBytes: 16_000 * 2 * 3));
    Assert(Near(WaveFileDuration.TryReadSeconds(canonical), 3), "a canonical 3 s WAV was not read as 3 s");

    // An odd-sized LIST chunk before the audio and a JUNK chunk after it are walked past.
    var listChunk = Chunk("LIST", new byte[5]);
    var withChunks = Write("chunks.wav", Wave(sampleRate: 48_000, dataBytes: 48_000 * 2 * 2,
        before: listChunk, after: Chunk("JUNK", new byte[12]), channels: 2));
    Assert(Near(WaveFileDuration.TryReadSeconds(withChunks), 1), "a WAV with LIST/JUNK chunks was misread");

    // A crash-recovered recording declares 0 data bytes; a streamed header can declare more
    // than the file holds. Both are measured to the end of the file.
    var zeroDeclared = Wave(sampleRate: 16_000, dataBytes: 32_000 * 4);
    BitConverter.GetBytes(0u).CopyTo(zeroDeclared, 40);
    Assert(Near(WaveFileDuration.TryReadSeconds(Write("zero.wav", zeroDeclared)), 4),
        "a zero data length was not measured to the end of the file");
    var overDeclared = Wave(sampleRate: 16_000, dataBytes: 32_000 * 2);
    BitConverter.GetBytes(uint.MaxValue).CopyTo(overDeclared, 40);
    Assert(Near(WaveFileDuration.TryReadSeconds(Write("over.wav", overDeclared)), 2),
        "an over-long data length was not clamped to the file");

    // fmt after data is still found.
    var fmtLast = new MemoryStream();
    fmtLast.Write("RIFF"u8); fmtLast.Write(BitConverter.GetBytes(0u)); fmtLast.Write("WAVE"u8);
    fmtLast.Write(Chunk("data", new byte[32_000]));
    fmtLast.Write(Chunk("fmt ", Wave(16_000, 0)[20..36]));
    Assert(Near(WaveFileDuration.TryReadSeconds(Write("fmt-last.wav", fmtLast.ToArray())), 1),
        "a fmt chunk after the data chunk was not found");

    // Everything unreadable is null, so the caller keeps its floor.
    var zeroRate = Wave(sampleRate: 16_000, dataBytes: 3200);
    BitConverter.GetBytes(0u).CopyTo(zeroRate, 28);
    var noData = Wave(16_000, 0)[..36];
    foreach (var (name, path) in new[]
    {
        ("missing", Path.Combine(directory, "missing.wav")),
        ("one byte", Write("one.wav", [1])),
        ("not RIFF", Write("song.mp3", Encoding.ASCII.GetBytes("ID3\u0004 not a wave file at all, really"))),
        ("RIFF but not WAVE", Write("avi.wav", [.. "RIFF"u8, 0, 0, 0, 0, .. "AVI "u8, .. new byte[40]])),
        ("zero byte rate", Write("zero-rate.wav", zeroRate)),
        ("no data chunk", Write("no-data.wav", noData)),
        ("truncated fmt", Write("truncated.wav", Wave(16_000, 0)[..30])),
        ("directory", directory),
    })
        Assert(WaveFileDuration.TryReadSeconds(path) is null, $"an unreadable file ({name}) did not read as null");
}

// #1569 behaviour, not only the formula: a daemon that answers after the old fixed
// wait (the floor) but inside the scaled one now succeeds for a long file, and the
// same daemon still times out for a short one.
static async Task TestParakeetScaledResponseTimeoutAsync(string root)
{
    var (executable, models) = await ParakeetFixtureAsync(root, "scaled");
    var floor = TimeSpan.FromMilliseconds(400);
    var replyDelay = TimeSpan.FromMilliseconds(1000);
    var timeouts = new ParakeetDaemonTimeouts(TimeSpan.FromSeconds(5), floor, TimeSpan.FromMilliseconds(20));
    var mode = new Mode { LocalEngine = "parakeet", LocalParakeetModel = "parakeet-v3" };

    // 120 s of audio: 400 ms + 120 * 400 / 30 ms = 2000 ms, so a 1000 ms reply lands.
    var longAudio = Path.Combine(root, "scaled-long.wav");
    await File.WriteAllBytesAsync(longAudio, Wave(sampleRate: 100, dataBytes: 100 * 2 * 120));
    var longProcess = new FakeProcess("{\"status\":\"ready\",\"provider\":\"cpu\"}\n",
        delayedReply: ("{\"text\":\"long file words\"}\n", replyDelay));
    using (var service = new ParakeetDaemonTranscriber(
        new StaticRuntime(executable), new RecordingLauncher(longProcess), models, timeouts: timeouts))
    {
        var result = await service.TranscribeAsync(longAudio, new TranscriptionWorkflowRequest(SelectedMode: mode));
        Assert(result.IsSuccess && result.Text == "long file words" && !longProcess.Terminated,
            $"a reply after the floor but inside the scaled wait was lost: {result.Failure?.Message}");
    }

    // 1 s of audio: 400 ms + 13 ms, so the same 1000 ms reply is a timeout as before.
    var shortAudio = Path.Combine(root, "scaled-short.wav");
    await File.WriteAllBytesAsync(shortAudio, Wave(sampleRate: 100, dataBytes: 100 * 2));
    var shortProcess = new FakeProcess("{\"status\":\"ready\",\"provider\":\"cpu\"}\n",
        delayedReply: ("{\"text\":\"late words\"}\n", replyDelay));
    using (var service = new ParakeetDaemonTranscriber(
        new StaticRuntime(executable), new RecordingLauncher(shortProcess), models, timeouts: timeouts))
    {
        var result = await service.TranscribeAsync(shortAudio, new TranscriptionWorkflowRequest(SelectedMode: mode));
        Assert(result.Failure?.Code == PortableTranscriptionErrorCode.TranscriptionFailed
            && result.Failure.Message == "The Parakeet daemon timed out." && shortProcess.Terminated,
            "a short clip no longer times out at the floor");
    }
}

// #1569: Dispose (app exit, on the UI thread) must not wait out a long file's scaled
// budget; as on main, it waits at most the floor, then the request ends as Cancelled.
static async Task TestParakeetDisposeBoundedByFloorAsync(string root)
{
    var (executable, models) = await ParakeetFixtureAsync(root, "dispose");
    var audio = Path.Combine(root, "dispose-long.wav");
    // 3000 s of audio at a 300 ms floor: a 30.3 s scaled budget.
    await File.WriteAllBytesAsync(audio, Wave(sampleRate: 10, dataBytes: 10 * 2 * 3000));
    var process = new FakeProcess("{\"status\":\"ready\",\"provider\":\"cpu\"}\n", blockAfterContent: true);
    var service = new ParakeetDaemonTranscriber(
        new StaticRuntime(executable), new RecordingLauncher(process), models,
        timeouts: new(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(20)));
    var request = service.TranscribeAsync(audio, new TranscriptionWorkflowRequest(
        SelectedMode: new Mode { LocalEngine = "parakeet", LocalParakeetModel = "parakeet-v3" }));
    await Task.Delay(100);
    var clock = System.Diagnostics.Stopwatch.StartNew();
    await Task.Run(service.Dispose).WaitAsync(TimeSpan.FromSeconds(10));
    clock.Stop();
    var result = await request.WaitAsync(TimeSpan.FromSeconds(10));
    Assert(clock.Elapsed < TimeSpan.FromSeconds(3),
        $"Dispose waited {clock.Elapsed} for a long request, not about the 300 ms floor");
    Assert(result.Failure?.Code == PortableTranscriptionErrorCode.Cancelled && process.Terminated,
        $"a request ended by Dispose was not Cancelled with the daemon killed: {result.Failure?.Code}");
}

// #1791: a prewarm loads the daemon the next request for the same mode reuses, and a
// request that arrives while the prewarm is still loading waits for it, not a second daemon.
static async Task TestParakeetPrewarmAsync(string root)
{
    var (executable, models) = await ParakeetFixtureAsync(root, "prewarm");
    var audio = Path.Combine(root, "prewarm.wav");
    await File.WriteAllBytesAsync(audio, Wave(sampleRate: 16_000, dataBytes: 3200));
    var timeouts = new ParakeetDaemonTimeouts(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(20));
    var mode = new Mode { LocalEngine = "parakeet", LocalParakeetModel = "parakeet-v3", Language = "en" };
    const string ready = "{\"status\":\"ready\",\"provider\":\"cpu\"}\n";
    const string words = "{\"text\":\"warm words\"}\n";
    // The daemon's reply to the prewarm's silent warm-up decode.
    const string warm = "{\"text\":\"\"}\n";

    // Prewarm, then dictate: the dictation starts no process of its own.
    FakeProcess? first = null;
    var launcher = new CountingLauncher(() => first = new FakeProcess(ready + warm + words));
    using (var service = new ParakeetDaemonTranscriber(new StaticRuntime(executable), launcher, models, timeouts: timeouts))
    {
        Assert(await service.PrewarmAsync(mode), "a prewarm of a downloaded Parakeet mode did not load the daemon");
        Assert(launcher.Starts == 1, $"a prewarm started {launcher.Starts} daemons, not 1");
        // The prewarm also ran one decode, so the first dictation does not pay ONNX's first-inference setup.
        var sent = Encoding.UTF8.GetString(first!.Input.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var clip = sent.Length == 1 ? JsonDocument.Parse(sent[0]).RootElement.GetProperty("audio_path").GetString() : null;
        Assert(clip is not null && clip.EndsWith(".wav", StringComparison.Ordinal),
            $"the prewarm did not send one warm-up decode: {string.Join(" | ", sent)}");
        Assert(!File.Exists(clip), "the prewarm left its warm-up clip behind");
        var header = ParakeetDaemonTranscriber.SilentWave(ParakeetDaemonTranscriber.WarmUpSeconds);
        Assert(header.Length == 44 + 16_000 * 2 * ParakeetDaemonTranscriber.WarmUpSeconds
            && Encoding.ASCII.GetString(header, 0, 4) == "RIFF" && Encoding.ASCII.GetString(header, 36, 4) == "data",
            "the warm-up clip is not a 16 kHz mono PCM16 WAV");
        var result = await service.TranscribeAsync(audio, new TranscriptionWorkflowRequest(Language: "en", SelectedMode: mode));
        Assert(result.IsSuccess && result.Text == "warm words", $"the request after a prewarm failed: {result.Failure?.Message}");
        Assert(launcher.Starts == 1, $"the request after a prewarm started a daemon ({launcher.Starts} in total)");
        Assert(await service.PrewarmAsync(mode) && launcher.Starts == 1, "a second prewarm of the same mode restarted the daemon");
    }

    // A dictation during the prewarm's model load waits for it: exactly 1 process in total.
    var slow = new CountingLauncher(() => new FakeProcess("",
        delayedReply: (ready + warm + words, TimeSpan.FromMilliseconds(300))));
    using (var service = new ParakeetDaemonTranscriber(new StaticRuntime(executable), slow, models, timeouts: timeouts))
    {
        var prewarm = service.PrewarmAsync(mode);
        await Task.Delay(50);
        Assert(!prewarm.IsCompleted && slow.Starts == 1, "the prewarm did not wait on the daemon's ready line");
        var result = await service.TranscribeAsync(audio, new TranscriptionWorkflowRequest(SelectedMode: mode))
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert(await prewarm, "the prewarm under a concurrent request did not load the daemon");
        Assert(result.IsSuccess && result.Text == "warm words", $"the request during a prewarm failed: {result.Failure?.Message}");
        Assert(slow.Starts == 1, $"a request during a prewarm started {slow.Starts} daemons in total, not 1");
    }

    // Same resolution as a request: a different request language is a different daemon.
    var relaunch = new CountingLauncher(() => new FakeProcess(ready + warm + words));
    using (var service = new ParakeetDaemonTranscriber(new StaticRuntime(executable), relaunch, models, timeouts: timeouts))
    {
        Assert(await service.PrewarmAsync(mode, "en"), "the prewarm with a request language failed");
        await service.TranscribeAsync(audio, new TranscriptionWorkflowRequest(Language: "ja", SelectedMode: mode));
        Assert(relaunch.Starts == 2 && relaunch.Requests[1].Arguments.SequenceEqual(new[]
        {
            "--model", Path.Combine(models, "Parakeet", "parakeet-v3"), "--language", "ja", "--engine", "nemo_transducer",
        }), "a request for another language reused the prewarmed daemon");
    }

    // Nothing to load: a model that is not downloaded, an unknown model, a Whisper mode.
    var idle = new CountingLauncher(() => new FakeProcess(ready));
    using (var service = new ParakeetDaemonTranscriber(new StaticRuntime(executable), idle, models, timeouts: timeouts))
    {
        foreach (var other in new[]
        {
            new Mode { LocalEngine = "parakeet", LocalParakeetModel = "parakeet-v2" },
            new Mode { LocalEngine = "parakeet", LocalParakeetModel = "not-a-model" },
            new Mode { LocalEngine = "whisper", Model = "base" },
        })
            Assert(!await service.PrewarmAsync(other), $"a prewarm of {other.LocalEngine}/{other.LocalParakeetModel} reported loaded");
        Assert(idle.Starts == 0, "a prewarm with nothing to load started a daemon");
    }

    // A daemon that fails to initialize leaves nothing loaded, and the request starts its own.
    var launches = 0;
    var failing = new CountingLauncher(() => new FakeProcess(++launches == 1
        ? "{\"status\":\"error\"}\n" : ready + words));
    using (var service = new ParakeetDaemonTranscriber(new StaticRuntime(executable), failing, models, timeouts: timeouts))
    {
        Assert(!await service.PrewarmAsync(mode), "a daemon that failed to initialize was reported loaded");
        var result = await service.TranscribeAsync(audio, new TranscriptionWorkflowRequest(SelectedMode: mode));
        Assert(result.IsSuccess && failing.Starts == 2, "the request after a failed prewarm did not start its own daemon");
    }

    // A daemon that dies during the warm-up decode is not reported loaded, and nothing stays running.
    var warmLaunches = 0;
    var dies = new CountingLauncher(() => new FakeProcess(++warmLaunches == 1 ? ready : ready + words));
    using (var service = new ParakeetDaemonTranscriber(new StaticRuntime(executable), dies, models, timeouts: timeouts))
    {
        Assert(!await service.PrewarmAsync(mode), "a daemon that died during the warm-up was reported loaded");
        var result = await service.TranscribeAsync(audio, new TranscriptionWorkflowRequest(SelectedMode: mode));
        Assert(result.IsSuccess && dies.Starts == 2, "the request after a failed warm-up did not start its own daemon");
    }

    // A cancelled prewarm kills the half-loaded daemon.
    var blocked = new FakeProcess("", blockAfterContent: true);
    using (var service = new ParakeetDaemonTranscriber(new StaticRuntime(executable), new RecordingLauncher(blocked), models, timeouts: timeouts))
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        Assert(!await service.PrewarmAsync(mode, cancellationToken: cancellation.Token) && blocked.Terminated,
            "a cancelled prewarm did not terminate the loading daemon");
    }
}

// macOS #3151 parity: every Parakeet cold load is recorded in LocalModelLoadActivity, so the
// recording overlay reads "Loading model…" while a dictation waits on it, and every exit
// (ready, failed start, crash, cancellation) ends it. A warm request records nothing.
static async Task TestParakeetLoadActivityAsync(string root)
{
    var (executable, models) = await ParakeetFixtureAsync(root, "load-activity");
    var audio = Path.Combine(root, "load-activity.wav");
    await File.WriteAllBytesAsync(audio, Wave(sampleRate: 16_000, dataBytes: 3200));
    var timeouts = new ParakeetDaemonTimeouts(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(20));
    var mode = new Mode { LocalEngine = "parakeet", LocalParakeetModel = "parakeet-v3", Language = "en" };
    const string ready = "{\"status\":\"ready\",\"provider\":\"cpu\"}\n";
    const string words = "{\"text\":\"loaded words\"}\n";
    TranscriptionWorkflowRequest Request(string? language = null) => new(Language: language, SelectedMode: mode);

    // First use: loading while the daemon starts, idle once it is ready; a warm reuse records nothing.
    var activity = new LocalModelLoadActivity();
    var seen = new List<bool>();
    activity.Changed += (_, _) => { lock (seen) seen.Add(activity.IsLoading); };
    var slow = new CountingLauncher(() => new FakeProcess("",
        delayedReply: (ready + words + words, TimeSpan.FromMilliseconds(300))));
    using (var service = new ParakeetDaemonTranscriber(
        new StaticRuntime(executable), slow, models, timeouts: timeouts, loadActivity: activity))
    {
        var first = service.TranscribeAsync(audio, Request());
        await Task.Delay(100);
        Assert(!first.IsCompleted && activity.IsLoading, "a dictation waiting on a cold load did not read as loading");
        Assert((await first).IsSuccess && !activity.IsLoading, "a finished cold load stayed in the ledger");
        Assert((await service.TranscribeAsync(audio, Request())).IsSuccess, "the warm request failed");
        lock (seen) Assert(seen.SequenceEqual(new[] { true, false }),
            $"first use and a warm reuse recorded [{string.Join(",", seen)}], not one load");
    }

    // A language switch restarts the daemon: one more load.
    activity = new LocalModelLoadActivity();
    var changes = 0;
    activity.Changed += (_, _) => Interlocked.Increment(ref changes);
    var relaunch = new CountingLauncher(() => new FakeProcess(ready + words));
    using (var service = new ParakeetDaemonTranscriber(
        new StaticRuntime(executable), relaunch, models, timeouts: timeouts, loadActivity: activity))
    {
        await service.TranscribeAsync(audio, Request("en"));
        await service.TranscribeAsync(audio, Request("ja"));
        Assert(relaunch.Starts == 2 && changes == 4 && !activity.IsLoading,
            $"a language switch recorded {changes} changes over {relaunch.Starts} starts, not two loads");
    }

    // A daemon that dies after a request: the next request's restart is a recorded load.
    activity = new LocalModelLoadActivity();
    changes = 0;
    activity.Changed += (_, _) => Interlocked.Increment(ref changes);
    var crashes = 0;
    var crashing = new CountingLauncher(() => new FakeProcess(++crashes == 1 ? ready : ready + words));
    using (var service = new ParakeetDaemonTranscriber(
        new StaticRuntime(executable), crashing, models, timeouts: timeouts, loadActivity: activity))
    {
        var died = await service.TranscribeAsync(audio, Request());
        Assert(died.Failure?.Message == "The Parakeet daemon stopped unexpectedly.", "the fake daemon did not die");
        Assert((await service.TranscribeAsync(audio, Request())).IsSuccess, "the restart after a crash failed");
        Assert(crashing.Starts == 2 && changes == 4 && !activity.IsLoading,
            $"a restart after a crash recorded {changes} changes over {crashing.Starts} starts, not two loads");
    }

    // A failed start, a missing daemon, a cancelled load and a timed-out load all end their load.
    activity = new LocalModelLoadActivity();
    changes = 0;
    activity.Changed += (_, _) => Interlocked.Increment(ref changes);
    using (var service = new ParakeetDaemonTranscriber(new StaticRuntime(executable),
        new RecordingLauncher(new FakeProcess("{\"status\":\"error\"}\n")), models, timeouts: timeouts, loadActivity: activity))
        Assert(!(await service.TranscribeAsync(audio, Request())).IsSuccess, "a failed start reported success");
    Assert(changes == 2 && !activity.IsLoading, "a failed start left its load in the ledger");
    using (var service = new ParakeetDaemonTranscriber(new MissingRuntime(),
        new RecordingLauncher(new FakeProcess(ready)), models, timeouts: timeouts, loadActivity: activity))
        Assert(!(await service.TranscribeAsync(audio, Request())).IsSuccess, "a missing daemon reported success");
    Assert(changes == 4 && !activity.IsLoading, "a missing daemon left its load in the ledger");
    var blocked = new FakeProcess("", blockAfterContent: true);
    using (var service = new ParakeetDaemonTranscriber(new StaticRuntime(executable),
        new RecordingLauncher(blocked), models, timeouts: timeouts, loadActivity: activity))
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var cancelled = await service.TranscribeAsync(audio, Request(), cancellation.Token);
        Assert(cancelled.Failure?.Code == PortableTranscriptionErrorCode.Cancelled && blocked.Terminated,
            "a cancelled cold load was not cancelled");
    }
    Assert(changes == 6 && !activity.IsLoading, "a cancelled load left its load in the ledger");
    using (var service = new ParakeetDaemonTranscriber(new StaticRuntime(executable),
        new RecordingLauncher(new FakeProcess("", blockAfterContent: true)), models,
        timeouts: new(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(20)),
        loadActivity: activity))
        Assert((await service.TranscribeAsync(audio, Request())).Failure?.Message == "The Parakeet daemon timed out.",
            "a startup that never answered did not time out");
    Assert(changes == 8 && !activity.IsLoading, "a timed-out load left its load in the ledger");

    // A prewarm is a load (its warm-up decode included); a dictation queued behind it reads loading.
    activity = new LocalModelLoadActivity();
    changes = 0;
    activity.Changed += (_, _) => Interlocked.Increment(ref changes);
    var prewarmLauncher = new CountingLauncher(() => new FakeProcess("",
        delayedReply: (ready + "{\"text\":\"\"}\n" + words, TimeSpan.FromMilliseconds(300))));
    using (var service = new ParakeetDaemonTranscriber(
        new StaticRuntime(executable), prewarmLauncher, models, timeouts: timeouts, loadActivity: activity))
    {
        var prewarm = service.PrewarmAsync(mode, "en");
        await Task.Delay(100);
        var queued = service.TranscribeAsync(audio, Request("en"));
        Assert(activity.IsLoading && !queued.IsCompleted, "a dictation queued behind a prewarm did not read as loading");
        Assert(await prewarm && (await queued).IsSuccess, "the prewarm or the queued dictation failed");
        Assert(changes == 2 && !activity.IsLoading && prewarmLauncher.Starts == 1,
            $"a prewarm and the dictation it served recorded {changes} changes, not one load");
        Assert(await service.PrewarmAsync(mode, "en") && changes == 2, "a prewarm of a loaded daemon recorded a load");
    }
    using (var service = new ParakeetDaemonTranscriber(new StaticRuntime(executable),
        new RecordingLauncher(new FakeProcess("", blockAfterContent: true)), models, timeouts: timeouts, loadActivity: activity))
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        Assert(!await service.PrewarmAsync(mode, cancellationToken: cancellation.Token), "a cancelled prewarm reported loaded");
    }
    Assert(changes == 4 && !activity.IsLoading, "a cancelled prewarm left its load in the ledger");

    Assert(ParakeetDaemonTranscriber.LoadActivityModelId == "parakeet", "the Parakeet ledger id drifted");
}

static async Task<(string Executable, string Models)> ParakeetFixtureAsync(string root, string name)
{
    var executable = Path.Combine(root, name + "-engine");
    await File.WriteAllBytesAsync(executable, [1]);
    var models = Path.Combine(root, name + "-models");
    var modelDirectory = Path.Combine(models, "Parakeet", "parakeet-v3");
    Directory.CreateDirectory(modelDirectory);
    foreach (var file in new[] { "encoder.int8.onnx", "decoder.int8.onnx", "joiner.int8.onnx", "tokens.txt" })
        await File.WriteAllBytesAsync(Path.Combine(modelDirectory, file), [1]);
    return (executable, models);
}

static byte[] Chunk(string id, byte[] body)
{
    var chunk = new MemoryStream();
    chunk.Write(Encoding.ASCII.GetBytes(id));
    chunk.Write(BitConverter.GetBytes((uint)body.Length));
    chunk.Write(body);
    if ((body.Length & 1) != 0) chunk.WriteByte(0);
    return chunk.ToArray();
}

// A PCM16 WAV: the canonical 44-byte layout unless extra chunks are given.
static byte[] Wave(int sampleRate, int dataBytes, byte[]? before = null, byte[]? after = null, short channels = 1)
{
    var format = new MemoryStream();
    format.Write(BitConverter.GetBytes((ushort)1));
    format.Write(BitConverter.GetBytes((ushort)channels));
    format.Write(BitConverter.GetBytes((uint)sampleRate));
    format.Write(BitConverter.GetBytes((uint)(sampleRate * channels * 2)));
    format.Write(BitConverter.GetBytes((ushort)(channels * 2)));
    format.Write(BitConverter.GetBytes((ushort)16));
    var body = new MemoryStream();
    body.Write("WAVE"u8);
    body.Write(Chunk("fmt ", format.ToArray()));
    if (before is not null) body.Write(before);
    body.Write(Chunk("data", new byte[dataBytes]));
    if (after is not null) body.Write(after);
    var file = new MemoryStream();
    file.Write("RIFF"u8);
    file.Write(BitConverter.GetBytes((uint)body.Length));
    body.Position = 0;
    body.CopyTo(file);
    return file.ToArray();
}

static void TestCredentials()
{
    var store = new MemoryCredentials();
    store.Values[("HyperWhisper", "OpenAIApiKey")] = Encoding.UTF8.GetBytes("secret-value");
    store.Values[("HyperWhisper", "LicenseKey")] = Encoding.UTF8.GetBytes("account-value");
    store.Values[("HyperWhisper", "MetaApiKey")] = Encoding.UTF8.GetBytes("meta-value");
    var source = new CredentialStoreCloudCredentialSource(store, new StaticIdentity());
    var api = source.GetCredentialAsync(CloudTranscriptionProvider.OpenAi, CancellationToken.None).Result;
    var routed = source.GetCredentialAsync(CloudTranscriptionProvider.HyperWhisperCloud, CancellationToken.None).Result;
    var meta = source.GetCredentialAsync(CloudTranscriptionProvider.Meta, CancellationToken.None).Result;
    Assert(api?.ApiKey == "secret-value" && api.DeviceId == "device-id", "API credential mapping changed");
    Assert(routed?.LicenseKey == "account-value" && routed.ApiKey is null, "account credential mapping changed");
    Assert(meta?.ApiKey == "meta-value" && meta.LicenseKey is null, "Meta credential mapping changed");
    Assert(store.ReadAccounts.SequenceEqual(["OpenAIApiKey", "LicenseKey", "MetaApiKey"]), "credential account names changed");

    // HasAccountKey is what Linux /health reads for key_present (issue #650); it
    // must agree with the LicenseKey CloudTranscriptionService refuses on.
    Assert(source.HasAccountKey(), "a stored account key reads as absent");
    store.Values[("HyperWhisper", "LicenseKey")] = Encoding.UTF8.GetBytes("  ");
    Assert(!source.HasAccountKey(), "a whitespace-only account key reads as present");
    store.Values.Remove(("HyperWhisper", "LicenseKey"));
    Assert(!source.HasAccountKey(), "a missing account key reads as present");
    store.Values[("HyperWhisper", "LicenseKey")] = [0xFF, 0xFE];
    Assert(!source.HasAccountKey()
            && source.GetCredentialAsync(CloudTranscriptionProvider.HyperWhisperCloud, CancellationToken.None).Result?.LicenseKey is null,
        "an undecodable account key reads as present");
}

// Replays shared-conformance/default-model-vectors.json through THIS head's own
// resolver (issue #580). The other three heads replay the same file through
// theirs: shared-core-rs/crates/hw-net/tests/default_model_vectors.rs,
// app/windows/HyperWhisper.SmokeTests/Program.cs and
// app/macos/hyperwhisperTests/DefaultModelConformanceVectorTests.swift.
//
// The row is asserted against the LITERAL in the file, never against a second
// call to the catalog. #566's assertion read the same function its guard read,
// which is why a four-way disagreement survived it.
static void TestDefaultModelVectors()
{
    var path = Path.Combine(AppContext.BaseDirectory, "default-model-vectors.json");
    Assert(File.Exists(path), $"default-model-vectors.json not found at {path}");
    using var document = JsonDocument.Parse(File.ReadAllText(path));
    var rows = document.RootElement.GetProperty("providers").EnumerateArray().ToArray();
    Assert(rows.Length >= 12, "default-model vectors look truncated");

    foreach (var row in rows)
    {
        var identifier = row.GetProperty("providerIdentifier").GetString()!;
        var entryId = row.GetProperty("catalogEntryId").GetString()!;
        var want = row.GetProperty("defaultModelId").GetString()!;

        Assert(ModeAwareTranscriptionRouter.TryMapProvider(identifier, out var provider),
            $"{identifier}: the portable head does not map this provider identifier");
        Assert(ModeAwareTranscriptionRouter.DefaultCloudModelId(provider) == want,
            $"{entryId}: the portable head's default model is not '{want}'");

        // The blank-model mode write path is what actually reaches a user: a
        // Local API mode write and a backup restore both leave the column empty.
        //
        // No `|| provider == HyperWhisperCloud` escape hatch. Every row in the
        // file is a BYOK entry — HyperWhisper Cloud selects by accuracy tier,
        // not by a model id, and is excluded from the vectors on purpose (see
        // the file's `notInCatalog` note and issue #600). An OR arm that is
        // unreachable today would quietly disarm this assertion for the one row
        // most likely to be added to the file by someone who did not read that
        // note, so the exclusion is enforced here instead.
        Assert(provider != CloudTranscriptionProvider.HyperWhisperCloud,
            $"{entryId}: HyperWhisper Cloud selects by accuracy tier, not by a default model id — see issue #600");
        Assert(ModeAwareTranscriptionRouter.DispatchedCloudModelId(provider, null, null) == want,
            $"{entryId}: a blank model column does not dispatch '{want}'");
    }
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

sealed class FakeTranscriber(string provider, bool available = true, string? text = null)
    : IRecordedAudioTranscriber
{
    public TranscriptionWorkflowRequest? LastRequest { get; private set; }
    public TranscriptionBackendCapability Capability => new(available, provider);
    public Task<PortableTranscriptionResult> TranscribeAsync(string path, string? language, CancellationToken token = default) =>
        Task.FromResult(PortableTranscriptionResult.Success(text ?? provider, provider));
    public Task<PortableTranscriptionResult> TranscribeAsync(string path, TranscriptionWorkflowRequest request, CancellationToken token = default)
    { LastRequest = request; return Task.FromResult(PortableTranscriptionResult.Success(text ?? provider, provider)); }
}

sealed class FailingCloud(CloudTranscriptionErrorCode code) : IBatchCloudTranscriptionClient
{
    public Task<CloudTranscriptionResult> TranscribeAsync(CloudTranscriptionRequest request, CancellationToken token = default) =>
        Task.FromResult(CloudTranscriptionResult.Failed(
            new CloudTranscriptionFailure(code, "refused", request.Provider), 1));
}

sealed class RecordingCloud : IBatchCloudTranscriptionClient
{
    public CloudTranscriptionRequest? LastRequest { get; private set; }
    public Task<CloudTranscriptionResult> TranscribeAsync(CloudTranscriptionRequest request, CancellationToken token = default)
    {
        LastRequest = request;
        return Task.FromResult(CloudTranscriptionResult.Success(new("cloud words", null, null, "upstream"), 1));
    }
}

sealed class StaticRuntime(string executable) : INativeRuntimeLocator
{
    public NativeRuntimeCapabilities Capabilities => new("linux-x64", "x64", true, true, true, new HashSet<NativeComputeBackend>());
    public PlatformResult<string> FindExecutable(string component) => PlatformResult<string>.Success(executable);
    public PlatformResult<string> FindLibrary(string component, NativeComputeBackend backend) => PlatformResult<string>.Failure("missing", "missing");
}

sealed class MissingRuntime : INativeRuntimeLocator
{
    public NativeRuntimeCapabilities Capabilities => new("linux-x64", "x64", true, true, true, new HashSet<NativeComputeBackend>());
    public PlatformResult<string> FindExecutable(string component) => PlatformResult<string>.Failure("missing", "missing");
    public PlatformResult<string> FindLibrary(string component, NativeComputeBackend backend) => PlatformResult<string>.Failure("missing", "missing");
}

sealed class RecordingLauncher(FakeProcess process) : IChildProcessLauncher
{
    public ChildProcessStartRequest? Request { get; private set; }
    public PlatformResult<IChildProcess> Start(ChildProcessStartRequest request)
    { Request = request; return PlatformResult<IChildProcess>.Success(process); }
}

sealed class CountingLauncher(Func<FakeProcess> next) : IChildProcessLauncher
{
    private int _starts;
    public int Starts => Volatile.Read(ref _starts);
    public List<ChildProcessStartRequest> Requests { get; } = [];
    public PlatformResult<IChildProcess> Start(ChildProcessStartRequest request)
    {
        lock (Requests) Requests.Add(request);
        Interlocked.Increment(ref _starts);
        return PlatformResult<IChildProcess>.Success(next());
    }
}

sealed class FakeProcess(
    string stdout, bool blockAfterContent = false, (string Line, TimeSpan Delay)? delayedReply = null) : IChildProcess
{
    public MemoryStream Input { get; } = new();
    public bool Terminated { get; private set; }
    private readonly Stream _output = delayedReply is { } reply
        ? new PrefixThenDelayedReplyStream(Encoding.UTF8.GetBytes(stdout), Encoding.UTF8.GetBytes(reply.Line), reply.Delay)
        : blockAfterContent
        ? new PrefixThenBlockStream(Encoding.UTF8.GetBytes(stdout))
        : new MemoryStream(Encoding.UTF8.GetBytes(stdout));
    public int Id => 42;
    public bool HasExited { get; private set; }
    public int? ExitCode => HasExited ? 0 : null;
    public Stream StandardInput => Input;
    public Stream StandardOutput => _output;
    public Stream StandardError => Stream.Null;
    public ValueTask<int> WaitForExitAsync(CancellationToken cancellationToken = default)
    { HasExited = true; return ValueTask.FromResult(0); }
    public ValueTask TerminateAsync(CancellationToken cancellationToken = default)
    { Terminated = true; HasExited = true; return ValueTask.CompletedTask; }
    public ValueTask DisposeAsync() { _output.Dispose(); return ValueTask.CompletedTask; }
}

sealed class PrefixThenBlockStream(byte[] prefix) : Stream
{
    private readonly MemoryStream _prefix = new(prefix);
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await _prefix.ReadAsync(buffer, cancellationToken);
        if (read > 0) return read;
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return 0;
    }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

// Serves the prefix (the daemon's ready line), then answers the next read only after
// the delay, measured from when that read starts: a daemon that is slow to transcribe.
sealed class PrefixThenDelayedReplyStream(byte[] prefix, byte[] reply, TimeSpan delay) : Stream
{
    private readonly MemoryStream _prefix = new(prefix);
    private readonly MemoryStream _reply = new(reply);
    private bool _delayed;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await _prefix.ReadAsync(buffer, cancellationToken);
        if (read > 0) return read;
        if (!_delayed)
        {
            await Task.Delay(delay, cancellationToken);
            _delayed = true;
        }
        read = await _reply.ReadAsync(buffer, cancellationToken);
        if (read > 0) return read;
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return 0;
    }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

sealed class MemoryCredentials : ICredentialStore
{
    public Dictionary<(string, string), byte[]> Values { get; } = [];
    public List<string> ReadAccounts { get; } = [];
    public PlatformResult<byte[]?> Read(string resource, string account)
    {
        ReadAccounts.Add(account);
        return PlatformResult<byte[]?>.Success(Values.TryGetValue((resource, account), out var value) ? value.ToArray() : null);
    }
    public PlatformResult Write(string resource, string account, ReadOnlySpan<byte> value) => PlatformResult.Success();
    public PlatformResult Delete(string resource, string account) => PlatformResult.Success();
}

sealed class StaticIdentity : IDeviceIdentityProvider
{
    public PlatformResult<DeviceIdentity> GetDeviceIdentity() =>
        PlatformResult<DeviceIdentity>.Success(new("device-id", DeviceIdentitySource.PlatformMachineId));
}

sealed class RecordingLiveSink : ILiveTranscriptSink
{
    public List<LiveTranscriptUpdate> Updates { get; } = [];
    public void OnTranscript(LiveTranscriptUpdate update) => Updates.Add(update);
}
