using HyperWhisper.Data.Entities;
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

    /// <summary>Stamps a label taken by <see cref="CaptureForHistory"/> on a history row.</summary>
    public static void Stamp(Transcript transcript, TranscriptionLabel? label) => TranscriptionLabels.Stamp(transcript, label);

    /// <summary>The tray menu's right-hand text: "Grok Voice Transcribe 2 · Cloud".</summary>
    public static string MenuText(TranscriptionLabel label)
    {
        var route = label.Route switch
        {
            TranscriptionRoute.HyperWhisperCloud => "Cloud",
            TranscriptionRoute.OwnKey => "Own key",
            _ => "On-device",
        };
        return $"{label.ModelName} · {route}";
    }
}
