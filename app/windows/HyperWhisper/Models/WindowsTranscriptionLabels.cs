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
    public static TranscriptionLabel? ForMode(Mode? mode) => TranscriptionLabels.ForMode(mode, LocalModelName);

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
    /// Stamps a label taken by <see cref="CaptureForHistory"/> on a history row, changed to the
    /// model that answered when HyperWhisper Cloud used another provider (#3388).
    /// </summary>
    public static void Stamp(Transcript transcript, TranscriptionLabel? label, string? answeredBy) =>
        TranscriptionLabels.Stamp(transcript, TranscriptionLabels.ForAnswer(label, answeredBy));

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
