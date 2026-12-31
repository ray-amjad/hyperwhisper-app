using System.IO;
using CommunityToolkit.Mvvm.Input;
using HyperWhisper.Localization;
using HyperWhisper.Services;

namespace HyperWhisper.ViewModels;

/// <summary>"Show in Explorer" for the selected recording.</summary>
public partial class HistoryViewModel
{
    /// <summary>Test seam: receives the file. Null opens Explorer.</summary>
    internal Action<string>? ShowFileOverride { get; set; }

    [RelayCommand]
    private void ShowInFolder()
    {
        if (SelectedTranscript?.AudioFilePath is not { Length: > 0 } path) return;

        // The file can be gone since the row was drawn. Explorer would open another folder then.
        if (!File.Exists(path))
        {
            SelectedTranscript.Refresh();
            ShowRetryFailed(Loc.S("history.audio.notAvailable"));
            return;
        }

        try
        {
            (ShowFileOverride ?? ExplorerFolder.ShowFile)(path);
        }
        catch (Exception ex)
        {
            LoggingService.Error($"HistoryViewModel: Explorer did not open: {ex.GetType().Name}", ex);
            ShowRetryFailed(Loc.S("settings.storage.error.openFolder", ex.Message));
        }
    }
}
