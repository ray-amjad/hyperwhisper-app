using HyperWhisper.Data.Entities;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.ViewModels;

/// <summary>History plays the original recording or the copy without its silences, as on macOS.</summary>
internal static class TrimmedPlaybackTests
{
    public static void Run(HistoryRepository repository, IAudioPlaybackService playback, string root)
    {
        Directory.CreateDirectory(root);
        string Audio(string name) { var path = Path.Combine(root, name); File.WriteAllText(path, "audio"); return path; }
        Transcript Row(string? audio, string? trimmed) => new()
        { Text = "row", Status = TranscriptStatus.Completed, AudioFilePath = audio, TrimmedAudioFilePath = trimmed };
        var both = Row(Audio("a.wav"), Audio("a-trimmed.wav"));
        var gone = Row(Audio("b.wav"), Path.Combine(root, "gone.wav"));
        using var history = new HistoryViewModel(repository, playback);

        history.UpdateSelection([both]);
        Assert(history is { HasTrimmedAudio: true, PlayTrimmed: true } && playback.LoadedFilePath == both.TrimmedAudioFilePath
            && history.PlaybackPath == both.TrimmedAudioFilePath, "the trimmed sound was not loaded first");
        history.PlayCommand.Execute(null);
        Assert(history.IsPlaying, "the recording did not play");
        history.PlayTrimmed = false;
        Assert(!history.IsPlaying && playback.LoadedFilePath == both.AudioFilePath && history.PlaybackPath == both.AudioFilePath,
            "the original was not loaded, or the old sound kept playing");

        // A trimmed copy that was cleaned up offers no choice and does not stop the original.
        history.UpdateSelection([gone]);
        Assert(!history.HasTrimmedAudio && history.PlaybackPath == gone.AudioFilePath && playback.LoadedFilePath == gone.AudioFilePath,
            "a missing trimmed copy was offered");
        history.UpdateSelection([both]);
        Assert(history.PlayTrimmed && playback.LoadedFilePath == both.TrimmedAudioFilePath, "another row kept the last choice");
        history.UpdateSelection([]);
        Assert(!history.HasTrimmedAudio && history.PlaybackPath is null, "no row still had a sound");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
