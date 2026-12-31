using HyperWhisper.Data.Entities;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.SharedCore;

namespace HyperWhisper.PortableApplication.Transcription;

/// <summary>
/// Post-processing that keeps the breaks the user dictated ("new line", "new paragraph"), as macOS
/// <c>performAIPostProcessingPreservingBreaks</c> and Windows <c>ProcessPreservingBreaksAsync</c> do.
/// The model merges a mid-body break whatever the prompt says, so it never sees one: each part between
/// two breaks is cleaned up on its own, and the breaks are put back. Text with no dictated break is one
/// part and costs one call, as before.
/// </summary>
public static class BreakPreservingPostProcessing
{
    private const string Break = "\n\n";

    /// <summary>The parts between the dictated breaks, trimmed, without the empty ones.</summary>
    public static IReadOnlyList<string> SplitOnDictatedBreaks(string text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : SharedCoreBridge.ProcessVoiceCommands(text)
                .Split(Break, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    public static async Task<PortablePostProcessingResult> ProcessAsync(
        ITranscriptionPostProcessor processor,
        string text,
        Mode mode,
        ApplicationContextSnapshot? applicationContext,
        Guid? recordingId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(processor);
        var segments = SplitOnDictatedBreaks(text);
        if (segments.Count <= 1)
            return await processor.ProcessAsync(text, mode, applicationContext, recordingId, cancellationToken)
                .ConfigureAwait(false);

        var output = new List<string>(segments.Count);
        PortablePostProcessingResult? applied = null;
        PortablePostProcessingResult? skipped = null;
        var model = (string?)null;
        foreach (var segment in segments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await processor.ProcessAsync(segment, mode, applicationContext, recordingId, cancellationToken)
                .ConfigureAwait(false);
            // The workflow's own test for a clean-up that ran; anything else keeps the part as it was said.
            if (result.WasApplied && !string.IsNullOrWhiteSpace(result.Text))
            {
                output.Add(result.Text.Trim());
                // Parts that ran on different models name no model: neither one made the whole text.
                model = applied is null ? result.Model
                    : string.Equals(model, result.Model, StringComparison.Ordinal) ? model : string.Empty;
                applied ??= result;
            }
            else
            {
                output.Add(segment);
                skipped ??= result;
            }
        }
        return applied is null
            ? PortablePostProcessingResult.Skipped(text, skipped?.FailureCode, skipped?.FailureMessage)
            // A part that stayed as it was said is still reported.
            : applied with
            {
                Text = string.Join(Break, output),
                Model = model,
                FailureCode = skipped?.FailureCode,
                FailureMessage = skipped?.FailureMessage,
            };
    }
}
