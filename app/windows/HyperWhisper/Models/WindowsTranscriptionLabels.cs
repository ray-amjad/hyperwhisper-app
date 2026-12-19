using HyperWhisper.Data.Entities;
using HyperWhisper.Localization;
using HyperWhisper.PortableApplication;

namespace HyperWhisper.Models;

/// <summary>
/// The Windows entry to the shared <see cref="TranscriptionLabels"/>: the same label rules as
/// Linux, with Windows' own names for its on-device models (the names the mode card already
/// drew: ParakeetModelInfo / WhisperModelInfo display names).
/// </summary>
public static class WindowsTranscriptionLabels
{
    public static TranscriptionLabel? ForMode(Mode? mode) => TranscriptionLabels.ForMode(mode, LocalModelName, ByokWireModel);

    /// <summary>
    /// The model an own-key request sends for a mode's stored id on Windows. Each service's
    /// <c>ResolveModelId</c> runs first (Deepgram, AssemblyAI, Soniox, ElevenLabs and Gemini
    /// resolve the alias table, whole key, case-insensitive, on the untrimmed id; Grok trims;
    /// the rest pass it through), then hw-net's builder applies its own rule
    /// (<c>SharedCoreBridge.ByokWireModelId</c>). So a Soniox mode on <c>STT-ASYNC-V5</c>
    /// sends, and reports, <c>stt-async-v6</c> here, though the Linux head sends it as is
    /// (#3217 review). The History label and the Local API <c>model</c> field both read this.
    /// </summary>
    public static string ByokWireModel(string provider, string? storedId)
    {
        var raw = storedId ?? string.Empty;
        var resolved = provider.Trim().ToLowerInvariant() switch
        {
            "deepgram" => CloudTranscriptionModels.ResolveDeepgramModelAlias(raw),
            "assemblyai" => CloudTranscriptionModels.ResolveAssemblyAIModelAlias(raw),
            "soniox" => CloudTranscriptionModels.ResolveSonioxModelAlias(raw),
            "elevenlabs" => CloudTranscriptionModels.ResolveElevenLabsModelAlias(raw),
            "gemini" => CloudTranscriptionModels.ResolveGeminiModelAlias(raw),
            "grok" => raw.Trim(),
            _ => raw,
        };
        return global::HyperWhisper.SharedCore.SharedCoreBridge.ByokWireModelId(provider, resolved);
    }

    /// <summary>The display name of an on-device model id, or null to keep the id.</summary>
    public static string? LocalModelName(string modelId) =>
        ParakeetModelInfo.AllModels.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase))?.DisplayName
        ?? WhisperModelInfo.AllModels.FirstOrDefault(m => string.Equals(m.Type, modelId, StringComparison.OrdinalIgnoreCase))?.DisplayName;

    /// <summary>
    /// The mode's label for a history row, read when its transcription starts: the editor edits
    /// the mode in place, so reading it after the request could save a model that did not run.
    /// Never throws (null): the label is decoration and a catalog fault must not lose the row.
    /// </summary>
    public static TranscriptionLabel? CaptureForHistory(Mode? mode)
    {
        try
        {
            return ForMode(mode);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// The label for a live-streaming session, read from the Streaming settings the session
    /// factory has just built its config from (provider, Deepgram model, HyperWhisper Cloud live
    /// tier), so the History row names what was streamed to, not the mode. Never throws (null).
    /// </summary>
    public static TranscriptionLabel? CaptureForStreaming(HyperWhisper.Services.SettingsService settings)
    {
        try
        {
            var provider = StreamingTranscriptionProviderExtensions.FromStorageValue(settings.StreamingProvider);
            return ForStreaming(provider,
                HyperWhisper.Services.Streaming.StreamingTranscriptionSessionFactory.ModelFor(provider, settings),
                settings.StreamingCloudTier);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The label for a live-streaming provider, model and HyperWhisper Cloud live tier.</summary>
    public static TranscriptionLabel? ForStreaming(StreamingTranscriptionProvider provider, string? model, string? cloudTier) =>
        TranscriptionLabels.ForStreaming(
            HyperWhisper.Services.Streaming.LiveProtocolStreamingStrategy.CoreProvider(provider), model, cloudTier);

    /// <summary>Stamps a label taken by <see cref="CaptureForHistory"/> on a history row.</summary>
    public static void Stamp(Transcript transcript, TranscriptionLabel? label) => TranscriptionLabels.Stamp(transcript, label);

    /// <summary>
    /// The hover text in the UI language: "Grok Voice Transcribe 2 · SpaceXAI · via HyperWhisper
    /// Cloud". Company and model names stay as the catalog spells them.
    /// </summary>
    public static string Tooltip(TranscriptionLabel label) =>
        label.Tooltip(TranscriptionRoutePhrases.ThisPcKey, key => Loc.S(key));

    /// <summary>
    /// The tray menu's right-hand text: "Grok Voice Transcribe 2 · HyperWhisper Cloud". The route
    /// word is the mode editor's own Source label for that route (HyperWhisper Cloud / API key /
    /// On-device), so it is translated wherever the editor is.
    /// </summary>
    public static string MenuText(TranscriptionLabel label) => $"{label.ModelName} · {RouteWord(label.Route)}";

    /// <summary>The mode editor's Source label for a route, in the UI language.</summary>
    public static string RouteWord(TranscriptionRoute route) => Loc.S(route switch
    {
        TranscriptionRoute.HyperWhisperCloud => "mode.editor.source.hyperwhisperCloud",
        TranscriptionRoute.OwnKey => "mode.editor.source.yourProvider",
        _ => "mode.editor.source.onDevice",
    });
}
