using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HyperWhisper.Localization;
using HyperWhisper.Services;

namespace HyperWhisper.ViewModels;

/// <summary>
/// Editing the text of the selected recording. "Edit" opens a draft and "Done" saves it.
/// Another selection drops the draft, as on macOS.
/// </summary>
public partial class HistoryViewModel
{
    /// <summary>Whether the detail view shows the editor.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeTextView))]
    private bool _isEditingText;

    /// <summary>The draft. It is saved by "Done" only.</summary>
    [ObservableProperty]
    private string _editedText = "";

    /// <summary>
    /// Whether Edit/Done is offered. The raw transcription stays as it was heard, and a row
    /// whose text is still being made has nothing to edit.
    /// </summary>
    public bool CanEditText =>
        SelectedTranscript is { IsProcessing: false, IsRetrying: false } && !ShowRawText;

    /// <summary>Whether the raw/processed button works: not over an open draft.</summary>
    public bool CanChangeTextView => !IsEditingText;

    [RelayCommand]
    private void ToggleTextEdit()
    {
        if (IsEditingText)
        {
            CommitTextEdit();
            return;
        }

        if (!CanEditText) return;
        EditedText = SelectedTranscript!.ProcessedDisplayText;
        IsEditingText = true;
    }

    /// <summary>Saves an open draft. False, with the draft still open, when it was not saved.</summary>
    private bool CommitTextEdit()
    {
        if (!IsEditingText || SelectedTranscript is not { } row) return true;

        try
        {
            if (EditedText != row.ProcessedDisplayText)
                _historyService.SaveEditedText(row.Id, EditedText);
        }
        catch (Exception ex)
        {
            LoggingService.Error($"HistoryViewModel: Saving the edited text of transcript {row.Id} failed", ex);
            ShowRetryFailed(Loc.S("errors.unhandled.message", ex.Message));
            return false;
        }

        IsEditingText = false;
        return true;
    }

    private void DropTextEdit()
    {
        IsEditingText = false;
        EditedText = "";
    }

    /// <summary>A retry that starts, or text that arrives, takes the place of an open draft.</summary>
    private void OnSelectedRowPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(TranscriptViewModel.Status) or nameof(TranscriptViewModel.IsRetrying))) return;
        if (!CanEditText) DropTextEdit();
        OnPropertyChanged(nameof(CanEditText));
    }

    partial void OnSelectedTranscriptChanging(TranscriptViewModel? oldValue, TranscriptViewModel? newValue)
    {
        if (oldValue != null) oldValue.PropertyChanged -= OnSelectedRowPropertyChanged;
        if (newValue != null) newValue.PropertyChanged += OnSelectedRowPropertyChanged;
    }
}
