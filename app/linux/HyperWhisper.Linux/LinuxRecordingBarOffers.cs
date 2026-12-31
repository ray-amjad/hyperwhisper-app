using HyperWhisper.Data.Entities;
using HyperWhisper.Linux.Overlay;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.PortableApplication.ViewModels;

namespace HyperWhisper.Linux;

/// <summary>
/// What the recording bar still holds when it stays after a dictation: a text that was not pasted
/// (Copy), or a recording that could not be read (Retry). A new recording or Close ends both.
/// </summary>
internal sealed class LinuxRecordingBarOffers(
    ApplicationShellViewModel viewModel,
    TranscriptionWorkflow workflow,
    ILinuxRecordingOverlayFeedback overlay,
    ITextInjectionService textInjection)
{
    private string? _text;
    private (Guid Row, TranscriptionWorkflowRequest Request)? _retry;

    /// <summary>The mode of the recording is gone: the user picks one of these. Raised on the UI thread.</summary>
    public Action<IReadOnlyList<Mode>>? PickMode { get; set; }

    public void Clear() => (_text, _retry) = (null, null);

    public void Delivered(PortableTranscriptionResult result, LinuxRecordingOverlayCompletion completion)
    {
        _retry = null;
        _text = completion is LinuxRecordingOverlayCompletion.Copied or LinuxRecordingOverlayCompletion.SecureField
            ? result.Text : null;
        overlay.Completed(completion);
    }

    /// <summary>True when the bar now offers Retry instead of the error.</summary>
    public bool OfferRetry(PortableTranscriptionResult result, TranscriptionWorkflowRequest request)
    {
        if (result is not { WorkflowErrorCode: TranscriptionWorkflow.RecordingUnreadableErrorCode, FailedTranscriptId: { } row })
            return false;
        _retry = (row, request);
        overlay.RetryOffered();
        return true;
    }

    /// <summary>Puts the text on the clipboard again, also after the user copied something else.</summary>
    public async Task CopyAsync()
    {
        if (_text is not { } text) return;
        textInjection.CancelPendingClipboardRestore();
        if ((await textInjection.CopyToClipboardAsync(text)).IsSuccess) overlay.CopyConfirmed();
        else overlay.Completed(LinuxRecordingOverlayCompletion.CopyFailed);
    }

    public async ValueTask<InteractionStopOutcome> RetryAsync(Mode? picked, CancellationToken cancellationToken)
    {
        if (_retry is not { } retry) return new(PlatformResult.Success(), false);
        var request = retry.Request;
        if (picked is not null) request = request with { SelectedMode = picked, ModeId = picked.Id, ModeName = picked.Name };
        else if (request.SelectedMode is not { } mode || viewModel.Modes.Items.All(item => item.Id != mode.Id))
        {
            PickMode?.Invoke(viewModel.Modes.Items.ToArray());
            return new(PlatformResult.Success(), false);
        }

        overlay.Transcribing();
        PortableTranscriptionResult result;
        try { result = await workflow.RetryTranscriptAsync(retry.Row, request, cancellationToken, injectText: true); }
        catch
        {
            overlay.RetryOffered();
            throw;
        }
        if (result.IsSuccess)
        {
            Delivered(result, LinuxInteractionRecordingSession.MapCompletion(result.InjectionOutcome));
            return InteractionStopOutcome.FromInjection(PlatformResult.Success(), result.InjectionOutcome,
                viewModel.Settings.RestoreClipboardAfterPaste);
        }
        if (result.WorkflowErrorCode == TranscriptionWorkflow.BusyErrorCode)
            overlay.RetryOffered();
        else
        {
            _retry = null;
            if (result.Failure?.Code == PortableTranscriptionErrorCode.Cancelled)
            {
                overlay.Cancelled();
                return new(PlatformResult.Success(), false);
            }
            overlay.Failed(LinuxRecordingOverlayErrorMapper.FromCode(
                LinuxInteractionRecordingSession.FailureCodeFor(result.WorkflowErrorCode), transcription: true));
        }
        return new(PlatformResult.Failure(result.WorkflowErrorCode ?? "workflow.transcription_failed",
            result.Failure?.Message ?? "Transcription failed."), false);
    }
}
