using CommunityToolkit.Mvvm.Input;
using HyperWhisper.Data.Entities;
using HyperWhisper.Localization;
using HyperWhisper.Services;
using HyperWhisper.Services.Transcription;

namespace HyperWhisper.ViewModels;

/// <summary>"Retry With...": any saved recording again, in the mode the user picks.</summary>
public partial class HistoryViewModel
{
    /// <summary>Test seam: finds a mode that still exists. Null asks the mode service.</summary>
    internal Func<Guid, Mode?>? FindModeOverride { get; set; }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RetryWithModeAsync(Mode? mode)
    {
        var source = SelectedTranscript;
        if (source == null || mode == null) return;

        if (!source.HasAudio)
        {
            ShowRetryFailed(Loc.S("transcripts.error.cannotRetry"));
            return;
        }

        // Asks first when another file job runs, before any audio is copied.
        if (await FileJobs.BeginAsync() is not { } ticket) return;

        string? failure = null;
        try
        {
            // The mode can be deleted while the menu or the question is up. Send nothing then.
            var find = FindModeOverride ?? ModeService.Instance.GetMode;
            if (find(mode.Id) is not { } live)
            {
                failure = Loc.S("errors.noModeSelected");
                return;
            }

            await TranscribeAgainJob.RunAsync(
                HistoryService.Instance,
                source.ToEntity(),
                source.AudioFilePath!,
                live.Name,
                (row, token) => _retryHandler.TranscribeNewRowAsync(row, live, token),
                ticket.Token);
        }
        catch (Exception ex)
        {
            LoggingService.Error($"HistoryViewModel: Transcribing transcript {source.Id} again failed: {ex.GetType().Name}", ex);
            failure = Loc.S("errors.retryFailed", ex.Message);
        }
        finally
        {
            FileJobs.End(ticket);
            if (failure != null) ShowRetryFailed(failure);
        }
    }
}
