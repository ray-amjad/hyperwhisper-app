using HyperWhisper.Data.Entities;
using HyperWhisper.Linux;
using HyperWhisper.Linux.Overlay;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;

/// <summary>What Copy and Retry on a recording bar that stays do.</summary>
static class RecordingBarOfferTests
{
    public static async Task RetryDeliversTheText()
    {
        var injection = new FakeTextInjection();
        var readable = false;
        await RecordingStatusAfterStopTests.RunWithStoreAsync(injection, (_, _) => Task.FromResult(readable),
            async (_, session, overlay, database, _) =>
            {
                Check((await session.StartAsync(InteractionRecordingKind.Batch)).IsSuccess, "the recording did not start");
                var stopped = await session.StopAsync();
                Check(stopped.Result.Error?.Code == TranscriptionWorkflow.RecordingUnreadableErrorCode, $"ended as {stopped.Result.Error?.Code}");
                Check(overlay.RetryOffers == 1 && !overlay.ShowedError, "the bar shows an error instead of Retry");
                var history = new HistoryRepository(database);
                var row = (await history.ListAsync()).Single();
                Check(row.Status == TranscriptStatus.Failed && File.Exists(row.AudioFilePath), "the recording was not kept");

                using var coordinator = new LinuxInteractionCoordinator(new FakeShortcuts(), new FakePushToTalk(), injection,
                    session, new InlineDispatcher());
                await coordinator.RetryRecordingAsync(token => session.Bar.RetryAsync(null, token));
                Check(injection.InjectedText is { Length: > 0 }, "the text of the retry did not go into the app in front");
                Check(injection.Events.Take(3).SequenceEqual(["capture", "session-start", "session-end"]), string.Join(",", injection.Events));
                Check(overlay.Completion == LinuxRecordingOverlayCompletion.Pasted, $"the bar ended as {overlay.Completion}");
                var after = (await history.ListAsync()).Single();
                Check(after.Id == row.Id && after.Status == TranscriptStatus.Completed, "the retry did not complete the same row");

                await session.Bar.RetryAsync(null, default);
                Check((await history.ListAsync()).Count == 1, "a finished retry ran again");
            });
    }

    public static Task DeletedModeIsAsked() => RecordingStatusAfterStopTests.RunWithStoreAsync(new FakeTextInjection(),
        (_, _) => Task.FromResult(false), async (shell, session, overlay, database, _) =>
        {
            Check((await session.StartAsync(InteractionRecordingKind.Batch)).IsSuccess, "the recording did not start");
            await session.StopAsync();
            var other = new Mode { Name = "Other", Language = "fr" };
            shell.Modes.Items.Clear();
            shell.Modes.Items.Add(other);
            IReadOnlyList<Mode>? offered = null;
            session.Bar.PickMode = modes => offered = modes;
            await session.Bar.RetryAsync(null, default);
            Check(offered?.Single() == other && !overlay.Completed, "a deleted mode was replaced without asking");
            Check((await session.Bar.RetryAsync(other, default)).Result.IsSuccess, "the picked mode did not run");
            Check((await new HistoryRepository(database).ListAsync()).Single().ModeId == other.Id, "the row keeps the deleted mode");
        });

    public static Task CopyCopiesAgain() => RecordingStatusAfterStopTests.RunWithStoreAsync(new FakeTextInjection(),
        (_, _) => Task.FromResult(true), async (shell, _, overlay, _, workflow) =>
        {
            var clipboard = new FakeTextInjection();
            var bar = new LinuxRecordingBarOffers(shell, workflow, overlay, clipboard);
            var result = PortableTranscriptionResult.Success("kept words", "test");
            bar.Delivered(result, LinuxRecordingOverlayCompletion.Pasted);
            await bar.CopyAsync();
            Check(clipboard.CopiedText is null, "a pasted text was copied");
            foreach (var completion in new[] { LinuxRecordingOverlayCompletion.Copied, LinuxRecordingOverlayCompletion.SecureField })
            {
                bar.Delivered(result, completion);
                await bar.CopyAsync();
                Check(clipboard.CopiedText == "kept words", $"{completion}: Copy copied '{clipboard.CopiedText}'");
            }
            Check(overlay.CopyConfirmations == 2, "Copy was not confirmed");
            bar.Clear();
            await bar.CopyAsync();
            Check(overlay.CopyConfirmations == 2, "Copy still had the text after Close");
        });

    public static async Task ReadableFiles()
    {
        var folder = Directory.CreateTempSubdirectory("hw-recording-file-").FullName;
        try
        {
            foreach (var (name, content, readable) in new (string, string?, bool)[]
            {
                ("good.wav", "RIFF0000WAVEfmt ", true), ("zeroed.wav", new string('\0', 64), false),
                ("cut.wav", "RIFF", false), ("gone.wav", null, false),
            })
            {
                var path = Path.Combine(folder, name);
                if (content is not null) await File.WriteAllTextAsync(path, content);
                Check(await RecordingFileCheck.BecomesReadableAsync(path, default) == readable, $"{name} read as {!readable}");
            }
            var late = Path.Combine(folder, "late.wav");
            var check = RecordingFileCheck.BecomesReadableAsync(late, default);
            await File.WriteAllTextAsync(late, "RIFF0000WAVEfmt ");
            Check(await check, "a file that was busy for a moment was not waited for");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
