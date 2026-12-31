using CommunityToolkit.Mvvm.ComponentModel;

namespace HyperWhisper.ViewModels;

/// <summary>
/// The recording as it was spoken, or without its silence when a transcription made such a
/// copy. That copy plays first, as on macOS.
/// </summary>
public partial class HistoryViewModel
{
    [ObservableProperty]
    private bool _playTrimmedAudio = true;

    /// <summary>The file that plays and that "Show in Explorer" shows.</summary>
    internal string? SelectedAudioPath =>
        PlayTrimmedAudio && SelectedTranscript?.HasTrimmedAudio == true
            ? SelectedTranscript.TrimmedAudioFilePath
            : SelectedTranscript?.AudioFilePath;

    partial void OnPlayTrimmedAudioChanged(bool value)
    {
        // Loading stops what plays now, so the two files never play over each other.
        if (SelectedTranscript?.HasTrimmedAudio == true) LoadSelectedAudio();
    }
}
