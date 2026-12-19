using HyperWhisper.Data.Entities;
using HyperWhisper.PortableApplication;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.SharedCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using IMigrator = Microsoft.EntityFrameworkCore.Migrations.IMigrator;

// Option A (December 2026): every place that names a mode's transcription model draws the model
// maker's logo, the model name and a route badge, from TranscriptionLabels. These pin the route
// mapping, the ONE company name (the catalog's vendorDisplayName, "SpaceXAI" for Grok), the model
// name per route, the history columns, and that a row saved before them keeps its old label.
static class TranscriptionLabelTests
{
    private const string PreviousMigration = "20260827090000_MigrateGoogleChirp3TierToGeminiTranscribe";

    public static async Task RunAsync(Func<string, ApplicationDb> openDatabase, string root)
    {
        HyperWhisperCloudGrok();
        HyperWhisperCloudBlankProvider();
        HyperWhisperCloudForeignModelFallsBackToTierDefault();
        RetiredIdsLabelTheirSuccessor();
        OwnKeyGrok();
        RemovedIdsLabelTheSentSuccessor();
        OwnKeyWireHookIsUsed();
        OnDeviceModels();
        RoutePhrasesComeFromTheCatalog();
        StreamingLabels();
        RoutesLikeTheRouter();
        RouteStorageRoundTrip();
        LegacyHistoryRows();
        StampRoundTrip();
        await MigrationAddsNullableColumnsAsync(openDatabase, root);
        Console.WriteLine("Transcription label tests passed.");
    }

    private static Mode Cloud(string? provider, string tier = "elevenLabsScribeV2", string? model = null) => new()
    {
        ProviderType = "cloud",
        Model = "cloud",
        CloudProvider = provider,
        CloudAccuracyTier = tier,
        CloudTranscriptionModel = model,
    };

    private static void HyperWhisperCloudGrok()
    {
        var label = TranscriptionLabels.ForMode(Cloud("hyperwhisper", "grokStt", "grok-voice-transcribe-2.0"))!;
        Check(label.Route == TranscriptionRoute.HyperWhisperCloud, $"route {label.Route}");
        Check(label.VendorName == "SpaceXAI", $"vendor '{label.VendorName}', want the catalog's 'SpaceXAI'");
        Check(label.ModelName == "Grok Voice Transcribe 2", $"model '{label.ModelName}'");
        Check(label.ModelId == "grok-voice-transcribe-2.0", $"model id '{label.ModelId}'");
        Check(label.LogoAssetName == "providerGrok", $"logo '{label.LogoAssetName}'");
        Check(label.Tooltip(TranscriptionRoutePhrases.ThisComputerKey) == "Grok Voice Transcribe 2 · SpaceXAI · via HyperWhisper Cloud",
            $"tooltip '{label.Tooltip(TranscriptionRoutePhrases.ThisComputerKey)}'");
    }

    // #3217 verify: a Cloud mode on nova-2-medical SENT nova-3-medical but its History label,
    // mode card and status bar read "Nova 3 General" (the tier default). An own-key mode on a
    // removed id recorded the stored id on its History row though hw-net sent the successor.
    private static void RemovedIdsLabelTheSentSuccessor()
    {
        foreach (var (tier, stored, sentId, sentName) in new[]
        {
            ("deepgramNova3", "nova-2-medical", "nova-3-medical", "Nova 3 Medical"),
            ("azureMaiTranscribe", "mai-transcribe-1.5", "mai-transcribe-2", "MAI-Transcribe 2"),
        })
        {
            var label = TranscriptionLabels.ForMode(Cloud("hyperwhisper", tier, stored))!;
            Check(label.ModelId == sentId && label.ModelName == sentName,
                $"a Cloud {tier} mode on {stored} reads '{label.ModelId}' / '{label.ModelName}', want {sentId} / {sentName}");
        }
        foreach (var (provider, stored, sentId) in new[]
        {
            ("deepgram", "nova-2-general", "nova-3-general"),
            ("deepgram", "nova-2-medical", "nova-3-medical"),
            ("assemblyai", "universal-3-5-pro", "assemblyai-stt-3-7"),
            ("mistral", "voxtral-mini-latest", "voxtral-mini-transcribe-3-0"),
            // #3217 review: the builder's case and padding rule, not a looser one.
            ("deepgram", " NOVA-2-General ", "nova-3-general"),
            ("soniox", "stt-async-v5", "stt-async-v6"),
            ("soniox", "STT-ASYNC-V5", "STT-ASYNC-V5"),
        })
        {
            var label = TranscriptionLabels.ForMode(Cloud(provider, model: stored))!;
            Check(label.Route == TranscriptionRoute.OwnKey && label.ModelId == sentId,
                $"an own-key {provider} mode on {stored} records '{label.ModelId}', want {sentId}");
        }
    }

    // A head that resolves ids before hw-net's builder (Windows) passes its own wire step.
    private static void OwnKeyWireHookIsUsed()
    {
        var label = TranscriptionLabels.ForMode(Cloud("soniox", model: "STT-ASYNC-V5"),
            ownKeyWireModel: (provider, stored) => provider == "soniox" && stored == "STT-ASYNC-V5" ? "stt-async-v6" : "unexpected")!;
        Check(label.ModelId == "stt-async-v6", $"the head's own-key wire step was not used: '{label.ModelId}'");
    }

    private static void HyperWhisperCloudBlankProvider()
    {
        // #1709: a blank provider on a cloud mode is HyperWhisper Cloud.
        foreach (var blank in new string?[] { null, "", "  " })
        {
            var label = TranscriptionLabels.ForMode(Cloud(blank, "grokStt"))!;
            Check(label.Route == TranscriptionRoute.HyperWhisperCloud && label.VendorName == "SpaceXAI",
                $"blank provider read {label.Route} / {label.VendorName}");
            // No stored model: the tier default, which is what the router sends.
            Check(label.ModelName == "Grok Voice Transcribe 2", $"blank model read '{label.ModelName}'");
        }
    }

    private static void HyperWhisperCloudForeignModelFallsBackToTierDefault()
    {
        var label = TranscriptionLabels.ForMode(Cloud("hyperwhisper", "grokStt", "scribe_v2"))!;
        Check(label.ModelId == "grok-voice-transcribe-2.0" && label.ModelName == "Grok Voice Transcribe 2",
            $"a model the tier does not offer drew '{label.ModelId}' / '{label.ModelName}', not the tier default");
        var eleven = TranscriptionLabels.ForMode(Cloud("hyperwhisper", "elevenLabsScribeV2"))!;
        Check(eleven.VendorName == "ElevenLabs" && eleven.ModelName == "Scribe v2", $"ElevenLabs read {eleven.VendorName} / {eleven.ModelName}");
    }

    // Codex review of #3216: the router sends a retired id's successor (alias first, then the
    // tier-membership check), so the label and the History stamp must name that successor, not
    // the tier default (Cloud) and not the stored id (own key).
    private static void RetiredIdsLabelTheirSuccessor()
    {
        foreach (var (tier, stored, want) in new[]
        {
            ("gemini", "gemini-2.5-flash-lite", "gemini-3.5-flash-lite"),
            ("gemini", "gemini-3.1-pro-preview", "gemini-3.8-flash"),
            ("openaiWhisper", "whisper-1", "gpt-transcribe"),
            ("geminiTranscribe", "gemini-3.5-transcribe", "gemini-transcribe-1"),
        })
        {
            var cloud = TranscriptionLabels.ForMode(Cloud("hyperwhisper", tier, stored))!;
            Check(cloud.Route == TranscriptionRoute.HyperWhisperCloud && cloud.ModelId == want,
                $"Cloud {tier} mode on '{stored}' labelled '{cloud.ModelId}', want the sent '{want}'");
        }
        // gemini-3.5-flash-lite is NOT the gemini tier default, so this pins the alias path
        // rather than the fallback.
        Check(SharedCoreBridge.CloudSttDefaultModel("gemini") != "gemini-3.5-flash-lite",
            "the gemini tier default became 3.5 Flash Lite; this test no longer tells alias from fallback");
        var lite = TranscriptionLabels.ForMode(Cloud("hyperwhisper", "gemini", "gemini-2.5-flash-lite"))!;
        Check(lite.ModelName == "Gemini 3.5 Flash Lite", $"Cloud 2.5 Flash Lite mode named '{lite.ModelName}'");

        foreach (var (provider, stored, want) in new[]
        {
            ("openai", "whisper-1", "gpt-transcribe"),
            ("openai", "gpt-4o-mini-transcribe-2025-12-15", "gpt-transcribe"),
            ("gemini", "gemini-2.5-flash-lite", "gemini-3.5-flash-lite"),
            ("gemini", "gemini-3.6-flash", "gemini-3.8-flash"),
            ("geminiTranscribe", "gemini-3.5-transcribe", "gemini-transcribe-1"),
        })
        {
            var own = TranscriptionLabels.ForMode(Cloud(provider, model: stored))!;
            Check(own.Route == TranscriptionRoute.OwnKey && own.ModelId == want,
                $"own-key {provider} mode on '{stored}' recorded '{own.ModelId}', want the sent '{want}'");
            var row = new Transcript();
            TranscriptionLabels.Stamp(row, own);
            Check(TranscriptionLabels.ForHistory(row)?.ModelId == want,
                $"own-key {provider} '{stored}' stamped History with '{TranscriptionLabels.ForHistory(row)?.ModelId}'");
        }
    }

    private static void OwnKeyGrok()
    {
        var label = TranscriptionLabels.ForMode(Cloud("grok", model: "grok-voice-transcribe-2.0"))!;
        Check(label.Route == TranscriptionRoute.OwnKey, $"own key route {label.Route}");
        Check(label.VendorName == "SpaceXAI", $"own key vendor '{label.VendorName}', want 'SpaceXAI' (not 'Grok')");
        Check(label.ModelName == "Grok Voice Transcribe 2", $"own key model '{label.ModelName}'");
        Check(label.Tooltip(TranscriptionRoutePhrases.ThisPcKey) == "Grok Voice Transcribe 2 · SpaceXAI · your SpaceXAI key",
            $"own key tooltip '{label.Tooltip(TranscriptionRoutePhrases.ThisPcKey)}'");
        // #1908: the retired 1.0 id reads as its successor.
        var retired = TranscriptionLabels.ForMode(Cloud("grok", model: "grok-voice-transcribe-1.0"))!;
        Check(retired.ModelName == "Grok Voice Transcribe 2", $"retired Grok id read '{retired.ModelName}'");
        // 2026-12-15: gpt-4o-transcribe left the lineup and reads as its successor.
        var openai = TranscriptionLabels.ForMode(Cloud("openai", model: "gpt-4o-transcribe"))!;
        Check(openai.VendorName == "OpenAI" && openai.ModelName == "GPT Transcribe" && openai.LogoAssetName == "providerOpenAI",
            $"OpenAI own key read {openai.VendorName} / {openai.ModelName} / {openai.LogoAssetName}");
    }

    private static void OnDeviceModels()
    {
        var parakeet = TranscriptionLabels.ForMode(
            new Mode { ProviderType = "local", LocalEngine = "parakeet", LocalParakeetModel = "parakeet-v2" },
            id => id == "parakeet-v2" ? "Parakeet V2 (English)" : null)!;
        Check(parakeet.Route == TranscriptionRoute.OnDevice, $"parakeet route {parakeet.Route}");
        Check(parakeet.VendorName == "NVIDIA" && parakeet.VendorKey == "nvidia", $"parakeet vendor {parakeet.VendorName}");
        Check(parakeet.ModelName == "Parakeet V2 (English)", $"parakeet model '{parakeet.ModelName}'");
        Check(parakeet.HasLogo, "parakeet has no logo");
        Check(parakeet.Tooltip(TranscriptionRoutePhrases.ThisComputerKey) == "Parakeet V2 (English) · NVIDIA · on this computer",
            $"parakeet tooltip '{parakeet.Tooltip(TranscriptionRoutePhrases.ThisComputerKey)}'");

        var whisper = TranscriptionLabels.ForMode(new Mode { ProviderType = "local", LocalEngine = "whisper", Model = "base" })!;
        Check(whisper.Route == TranscriptionRoute.OnDevice && whisper.VendorName == "OpenAI" && whisper.ModelName == "base",
            $"whisper read {whisper.Route} / {whisper.VendorName} / {whisper.ModelName}");
        Check(TranscriptionLabels.LocalVendor("nemotron-speech-streaming").Name == "NVIDIA", "nemotron is not NVIDIA");
        Check(TranscriptionLabels.LocalVendor("cohere-transcribe").Name == "Cohere", "cohere is not Cohere");
        Check(TranscriptionLabels.ForMode(null) is null, "no mode drew a label");
    }

    // Review round 1: cloud vs on-device is the routers' own test (ProviderType == "cloud"), never
    // the legacy Model column. A local mode an older editor left with Model = "cloud" runs on
    // device (ModeAwareTranscriptionRouter, TranscriptionOrchestrator) and must say so.
    private static void RoutePhrasesComeFromTheCatalog()
    {
        // The hover text's route phrase is read from the head's catalog; the vendor and model
        // stay as the catalog spells them, and the vendor fills the own-key placeholder.
        var german = new Dictionary<string, string>
        {
            [TranscriptionRoutePhrases.HyperWhisperCloudKey] = "über HyperWhisper Cloud",
            [TranscriptionRoutePhrases.OwnKeyKey] = "dein {0}-Schlüssel",
            [TranscriptionRoutePhrases.ThisComputerKey] = "auf diesem Computer",
        };
        string? Text(string key) => german.TryGetValue(key, out var value) ? value : null;
        var cloud = TranscriptionLabels.ForMode(Cloud("hyperwhisper", "grokStt"))!;
        Check(cloud.Tooltip(TranscriptionRoutePhrases.ThisComputerKey, Text) == "Grok Voice Transcribe 2 · SpaceXAI · über HyperWhisper Cloud",
            $"translated cloud tooltip '{cloud.Tooltip(TranscriptionRoutePhrases.ThisComputerKey, Text)}'");
        var own = TranscriptionLabels.ForMode(Cloud("grok", model: "grok-voice-transcribe-2.0"))!;
        Check(own.RoutePhrase(TranscriptionRoutePhrases.ThisComputerKey, Text) == "dein SpaceXAI-Schlüssel",
            $"translated own-key phrase '{own.RoutePhrase(TranscriptionRoutePhrases.ThisComputerKey, Text)}'");
        var local = TranscriptionLabels.ForLocalModel("parakeet-v3", "Parakeet V3");
        Check(local.RoutePhrase(TranscriptionRoutePhrases.ThisComputerKey, Text) == "auf diesem Computer",
            $"translated on-device phrase '{local.RoutePhrase(TranscriptionRoutePhrases.ThisComputerKey, Text)}'");
        // A catalog that misses (Linux hands the key back) reads the English, never the key.
        Check(local.RoutePhrase(TranscriptionRoutePhrases.ThisPcKey, key => key) == "on this PC",
            $"missing key read '{local.RoutePhrase(TranscriptionRoutePhrases.ThisPcKey, key => key)}'");
        // A broken translation (no placeholder slot it can fill) falls back, it does not throw.
        Check(own.RoutePhrase(TranscriptionRoutePhrases.ThisPcKey, key => key == TranscriptionRoutePhrases.OwnKeyKey ? "{1} key" : null)
            == "your SpaceXAI key", "a malformed own-key format threw or read wrong");
    }

    private static void StreamingLabels()
    {
        // HyperWhisper Cloud live: the tier's streaming model; a tier with no live route falls
        // back to Deepgram, as the core's relay path does.
        foreach (var tier in new string?[] { null, "deepgramNova3", "grokStt" })
        {
            var cloud = TranscriptionLabels.ForStreaming(LiveTranscriptionProvider.HyperWhisperCloud, null, tier)!;
            Check(cloud.Route == TranscriptionRoute.HyperWhisperCloud && cloud.VendorKey == "deepgram"
                && cloud.ModelId == "nova-3-general" && cloud.ModelName == "Nova 3 General",
                $"cloud live tier '{tier}' read {cloud.Route} / {cloud.VendorKey} / {cloud.ModelId} / {cloud.ModelName}");
        }
        var gemini = TranscriptionLabels.ForStreaming(LiveTranscriptionProvider.HyperWhisperCloud, null, "geminiTranscribe")!;
        Check(gemini.VendorKey == "google" && gemini.ModelId == "gemini-3.5-transcribe-live",
            $"cloud Gemini live read {gemini.VendorKey} / {gemini.ModelId}");

        // Own key: SpaceXAI's socket sends the grokStt default; Deepgram sends the model box.
        var grok = TranscriptionLabels.ForStreaming(LiveTranscriptionProvider.Grok, null, "deepgramNova3")!;
        Check(grok.Route == TranscriptionRoute.OwnKey && grok.VendorName == "SpaceXAI" && grok.ModelName == "Grok Voice Transcribe 2",
            $"own-key xAI live read {grok.Route} / {grok.VendorName} / {grok.ModelName}");
        var deepgram = TranscriptionLabels.ForStreaming(LiveTranscriptionProvider.Deepgram, "nova-3-medical", null)!;
        Check(deepgram.Route == TranscriptionRoute.OwnKey && deepgram.ModelName == "Nova 3 Medical",
            $"own-key Deepgram live read {deepgram.Route} / {deepgram.ModelName}");
        var deepgramDefault = TranscriptionLabels.ForStreaming(LiveTranscriptionProvider.Deepgram, "  ", null)!;
        Check(deepgramDefault.ModelId == "nova-3-general", $"blank Deepgram model read '{deepgramDefault.ModelId}'");
        var geminiOwn = TranscriptionLabels.ForStreaming(LiveTranscriptionProvider.GeminiTranscribe, null, null)!;
        Check(geminiOwn.Route == TranscriptionRoute.OwnKey && geminiOwn.ModelId == "gemini-3.5-transcribe-live",
            $"own-key Gemini live read {geminiOwn.Route} / {geminiOwn.ModelId}");
        // ElevenLabs' live model has no catalog row: the company only, never the batch Scribe v2.
        var eleven = TranscriptionLabels.ForStreaming(LiveTranscriptionProvider.ElevenLabs, null, null)!;
        Check(eleven.Route == TranscriptionRoute.OwnKey && eleven.VendorName == "ElevenLabs" && eleven.ModelName == "ElevenLabs"
            && eleven.ModelId == "", $"own-key ElevenLabs live read {eleven.VendorName} / {eleven.ModelId} / {eleven.ModelName}");
        var stamped = new Transcript();
        TranscriptionLabels.Stamp(stamped, eleven);
        Check(TranscriptionLabels.ForHistory(stamped) is { ModelName: "ElevenLabs" }, "a company-only live label does not read back");

        // On-device live engines name the head's model.
        var parakeet = TranscriptionLabels.ForStreaming(LiveTranscriptionProvider.ParakeetLocal, "parakeet-v2", null,
            id => id == "parakeet-v2" ? "Parakeet V2 (English)" : null)!;
        Check(parakeet.Route == TranscriptionRoute.OnDevice && parakeet.VendorName == "NVIDIA" && parakeet.ModelName == "Parakeet V2 (English)",
            $"parakeet live read {parakeet.Route} / {parakeet.VendorName} / {parakeet.ModelName}");
    }

    private static void RoutesLikeTheRouter()
    {
        var legacyLocal = TranscriptionLabels.ForMode(new Mode
        {
            ProviderType = "local", LocalEngine = "whisper", Model = "cloud", ModelType = "small",
            CloudProvider = "hyperwhisper", CloudAccuracyTier = "grokStt",
        })!;
        Check(legacyLocal.Route == TranscriptionRoute.OnDevice, $"local mode with Model=cloud read {legacyLocal.Route}");
        Check(legacyLocal.ModelId == "small" && legacyLocal.VendorName == "OpenAI",
            $"local mode with Model=cloud named {legacyLocal.ModelId} / {legacyLocal.VendorName}");

        var noType = TranscriptionLabels.ForMode(new Mode { ProviderType = "local", LocalEngine = "whisper", Model = "cloud" })!;
        Check(noType.Route == TranscriptionRoute.OnDevice && noType.ModelId == "base",
            $"local mode with only Model=cloud read {noType.Route} / {noType.ModelId}");

        var row = new Transcript();
        TranscriptionLabels.Stamp(row, legacyLocal);
        Check(row.TranscriptionRoute == "onDevice", $"local mode with Model=cloud saved route {row.TranscriptionRoute}");

        var upper = TranscriptionLabels.ForMode(new Mode { ProviderType = "Cloud", Model = "base", CloudProvider = "hyperwhisper", CloudAccuracyTier = "grokStt" })!;
        Check(upper.Route == TranscriptionRoute.HyperWhisperCloud, $"ProviderType=Cloud read {upper.Route}");

        var parakeetBlank = TranscriptionLabels.ForMode(new Mode { ProviderType = "local", LocalEngine = "parakeet", LocalParakeetModel = " " })!;
        Check(parakeetBlank.ModelId == "parakeet-v3", $"blank parakeet id read '{parakeetBlank.ModelId}'");

        Check(!TranscriptionLabels.IsCloudMode(new Mode { ProviderType = "local", Model = "cloud" }), "IsCloudMode read Model");
    }

    private static void RouteStorageRoundTrip()
    {
        foreach (var route in Enum.GetValues<TranscriptionRoute>())
            Check(TranscriptionLabels.RouteFromStorage(TranscriptionLabels.RouteToStorage(route)) == route, $"route {route} did not round-trip");
        Check(TranscriptionLabels.RouteFromStorage("cloud") is null, "an unknown route parsed");
    }

    private static void LegacyHistoryRows()
    {
        // Saved before the columns existed: no route, only the provider text. Nothing is guessed.
        var legacy = new Transcript { TranscriptionProvider = "HyperWhisper Cloud" };
        Check(TranscriptionLabels.ForHistory(legacy) is null, "a legacy row drew a model label");
        Check(TranscriptionLabels.ForHistory(new Transcript { TranscriptionRoute = "hyperwhisperCloud" }) is null,
            "a row with a route but no model drew a label");
        Check(TranscriptionLabels.ForHistory(null) is null, "no row drew a label");
    }

    private static void StampRoundTrip()
    {
        var label = TranscriptionLabels.ForMode(Cloud("hyperwhisper", "grokStt", "grok-voice-transcribe-2.0"))!;
        var row = new Transcript { TranscriptionProvider = "HyperWhisper Cloud" };
        TranscriptionLabels.Stamp(row, label);
        Check(row.TranscriptionRoute == "hyperwhisperCloud" && row.TranscriptionVendor == "xai"
            && row.TranscriptionModelId == "grok-voice-transcribe-2.0" && row.TranscriptionModelName == "Grok Voice Transcribe 2",
            $"stamp wrote {row.TranscriptionRoute}/{row.TranscriptionVendor}/{row.TranscriptionModelId}/{row.TranscriptionModelName}");
        var back = TranscriptionLabels.ForHistory(row)!;
        Check(back == label, $"the stamped row read back as {back}, not {label}");
        var local = TranscriptionLabels.FromStored("onDevice", "nvidia", "parakeet-v2", "Parakeet V2 (English)")!;
        Check(local.VendorName == "NVIDIA" && local.IsOnDevice, $"stored on-device row read {local.VendorName}");
        TranscriptionLabels.Stamp(row, null);
        Check(row.TranscriptionModelId == "grok-voice-transcribe-2.0", "stamping null cleared the row");
    }

    private static async Task MigrationAddsNullableColumnsAsync(Func<string, ApplicationDb> openDatabase, string root)
    {
        Directory.CreateDirectory(root);
        var database = openDatabase(root);
        var legacyId = Guid.NewGuid();
        await using (var context = database.CreateContext())
        {
            await context.Database.GetService<IMigrator>().MigrateAsync(PreviousMigration);
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"Transcripts\" (\"Id\", \"Text\", \"Date\", \"Duration\", \"Status\", \"TranscriptionProvider\", \"RetryCount\") "
                + "VALUES ({0}, 'old', '2026-01-01 00:00:00', 1.0, 1, 'HyperWhisper Cloud', 0)", legacyId);
        }
        await database.MigrateAsync();
        await using (var context = database.CreateContext())
        {
            var legacy = await context.Transcripts.SingleAsync(t => t.Id == legacyId);
            Check(legacy.TranscriptionRoute is null && legacy.TranscriptionModelId is null && legacy.TranscriptionProvider == "HyperWhisper Cloud",
                "the migration changed a legacy row");
            Check(TranscriptionLabels.ForHistory(legacy) is null, "a migrated legacy row drew a model label");
            var row = new Transcript { Text = "new", TranscriptionProvider = "HyperWhisper Cloud" };
            TranscriptionLabels.Stamp(row, TranscriptionLabels.ForMode(Cloud("hyperwhisper", "grokStt")));
            context.Transcripts.Add(row);
            await context.SaveChangesAsync();
        }
        await using (var context = database.CreateContext())
        {
            var saved = TranscriptionLabels.ForHistory(await context.Transcripts.SingleAsync(t => t.Text == "new"));
            Check(saved is { ModelName: "Grok Voice Transcribe 2", VendorName: "SpaceXAI", Route: TranscriptionRoute.HyperWhisperCloud },
                $"a saved row read back as {saved}");
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Transcription label: " + message);
    }
}
