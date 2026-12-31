// OPTION A MODEL LABEL (December 2026)
//
// Every place that names a mode's transcription model draws the maker's logo, the model name and
// a route badge, from the shared TranscriptionLabels. These pin the Windows entry
// (WindowsTranscriptionLabels): a HyperWhisper Cloud mode names its real model and the catalog's
// company name, an own-key mode is badged as such, an on-device mode uses Windows' model names,
// the history columns round-trip, and a row saved before the columns existed draws no label.
// The macOS counterpart is hyperwhisperTests/TranscriptionLabelTests.swift.

using HyperWhisper.Data.Entities;
using HyperWhisper.Models;
using HyperWhisper.PortableApplication;

namespace HyperWhisper.SmokeTests;

internal static class TranscriptionLabelChecks
{
    public static void RunAll(Action<string, Action> run)
    {
        run("model label: a HyperWhisper Cloud Grok mode names Grok Voice Transcribe 2 by SpaceXAI", () =>
        {
            var mode = new Mode { ProviderType = "cloud", CloudProvider = "hyperwhisper", CloudAccuracyTier = "grokStt", CloudTranscriptionModel = null };
            var label = WindowsTranscriptionLabels.ForMode(mode);
            Assert(label is not null, "no label for a cloud mode");
            Assert(label!.Route == TranscriptionRoute.HyperWhisperCloud, $"route {label.Route}");
            Assert(label.ModelName == "Grok Voice Transcribe 2", $"model {label.ModelName}");
            Assert(label.VendorName == "SpaceXAI", $"vendor {label.VendorName}");
            Assert(label.Tooltip(TranscriptionRoutePhrases.ThisPcKey) == "Grok Voice Transcribe 2 · SpaceXAI · via HyperWhisper Cloud", label.Tooltip(TranscriptionRoutePhrases.ThisPcKey));
            Assert(label.LogoAssetName == "providerGrok", $"logo {label.LogoAssetName}");
        });

        run("model label: an own-key Grok mode says SpaceXAI, not Grok", () =>
        {
            var mode = new Mode { ProviderType = "cloud", CloudProvider = "grok", CloudTranscriptionModel = "grok-voice-transcribe-2.0" };
            var label = WindowsTranscriptionLabels.ForMode(mode)!;
            Assert(label.Route == TranscriptionRoute.OwnKey, $"route {label.Route}");
            Assert(label.VendorName == "SpaceXAI", $"vendor {label.VendorName}");
            Assert(label.Tooltip(TranscriptionRoutePhrases.ThisPcKey).EndsWith("· your SpaceXAI key", StringComparison.Ordinal), label.Tooltip(TranscriptionRoutePhrases.ThisPcKey));
        });

        run("model label: an on-device Parakeet mode is NVIDIA, on this PC, with Windows' model name", () =>
        {
            var parakeet = ParakeetModelInfo.AllModels[0];
            var mode = new Mode { ProviderType = "local", LocalEngine = "parakeet", LocalParakeetModel = parakeet.Id };
            var label = WindowsTranscriptionLabels.ForMode(mode)!;
            Assert(label.Route == TranscriptionRoute.OnDevice, $"route {label.Route}");
            Assert(label.VendorName == "NVIDIA", $"vendor {label.VendorName}");
            Assert(label.ModelName == parakeet.DisplayName, $"model {label.ModelName}");
            Assert(label.Tooltip(TranscriptionRoutePhrases.ThisPcKey).EndsWith("· on this PC", StringComparison.Ordinal), label.Tooltip(TranscriptionRoutePhrases.ThisPcKey));
        });

        run("model label: a new history row stamps the model and reads it back; a legacy row draws none", () =>
        {
            var mode = new Mode { ProviderType = "cloud", CloudProvider = "hyperwhisper", CloudAccuracyTier = "grokStt" };
            var row = new Transcript { TranscriptionProvider = "HyperWhisper Cloud" };
            // Taken as the request starts; an edit to the mode before it completes changes nothing.
            var captured = WindowsTranscriptionLabels.CaptureForHistory(mode);
            mode.ProviderType = "local";
            mode.Model = "parakeet-v3";
            WindowsTranscriptionLabels.Stamp(row, captured, "grok/grok-voice-transcribe-2.0");
            Assert(row.TranscriptionRoute == "hyperwhisperCloud", $"route column {row.TranscriptionRoute}");
            Assert(row.TranscriptionVendor == "xai", $"vendor column {row.TranscriptionVendor}");
            var back = TranscriptionLabels.ForHistory(row);
            Assert(back is not null && back.ModelName == "Grok Voice Transcribe 2" && back.VendorName == "SpaceXAI", "stamped row did not read back");

            var legacy = new Transcript { TranscriptionProvider = "HyperWhisper Cloud" };
            Assert(TranscriptionLabels.ForHistory(legacy) is null, "a row saved before the model was stored must keep its old label");
        });

        run("model label: History names the model that answered, not the one that was asked for (#3388)", () =>
        {
            var mode = new Mode { ProviderType = "cloud", CloudProvider = "hyperwhisper", CloudAccuracyTier = "elevenLabs", CloudTranscriptionModel = "scribe_v2" };
            var row = new Transcript { TranscriptionProvider = "HyperWhisper Cloud" };
            WindowsTranscriptionLabels.Stamp(row, WindowsTranscriptionLabels.CaptureForHistory(mode), "deepgram/nova-3-general");
            Assert(row.TranscriptionVendor == "deepgram" && row.TranscriptionModelId == "nova-3-general",
                $"the row names {row.TranscriptionVendor}/{row.TranscriptionModelId}");
            WindowsTranscriptionLabels.Stamp(row, WindowsTranscriptionLabels.CaptureForHistory(mode), "elevenlabs/scribe_v2");
            Assert(row.TranscriptionModelId == "scribe_v2", $"a direct answer names {row.TranscriptionModelId}");
        });
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
