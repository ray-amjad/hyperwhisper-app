using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using HyperWhisper.Data.Entities;
using HyperWhisper.PortableApplication.Persistence;

// Issue #638, the Linux half. A Getting Started click ticked its row, and a click on a ticked row
// un-ticked it and stayed on Home. Now a click only opens the page, and the tick follows the work.
static class GettingStartedRenderTests
{
    public const string ProbeArgument = "--probe-getting-started";

    public static Task RunAsync() =>
        XvfbProbe.RunAsync(ProbeArgument, "the #638 Getting Started probe", "en", "1440x900");

    public static int RunProbe() => MainWindowProbe.Run(async probe =>
    {
        var home = probe.Shell.Home;
        (string Card, object Page, Func<bool> Done)[] rows =
        [
            ("Shortcuts card", probe.Shell.Shortcuts, () => home.IsShortcutsStepComplete),
            ("Modes card", probe.Shell.Modes, () => home.IsModeStepComplete),
            ("Vocabulary card", probe.Shell.Vocabulary, () => home.IsVocabularyStepComplete),
        ];
        await Click(done: false);
        probe.Expect("nothing done: section shown", home.ShowGettingStarted, true);

        probe.Shell.Settings.ToggleShortcutKey = "F9";
        await new ModeRepository(new ApplicationDb(probe.Services.Paths)).CreateSafelyAsync(new Mode { Name = "Mine" });
        probe.Shell.Vocabulary.Word = "HyperWhisper";
        await probe.Shell.Vocabulary.SaveAsync();
        await Click(done: true);
        probe.Expect("no transcript yet: Start Recording ticked", home.IsRecordingStepComplete, false);

        await new HistoryRepository(new ApplicationDb(probe.Services.Paths), probe.Services.Paths)
            .AddAsync(new Transcript { Text = "one", Status = TranscriptStatus.Completed, Date = DateTime.UtcNow });
        probe.GoTo("history");
        await GoHome();
        probe.Expect("all four done: section shown", home.ShowGettingStarted, false);

        // Two clicks per row: each opens the page and neither changes the tick.
        async Task Click(bool done)
        {
            await GoHome();
            foreach (var ((card, page, isDone), index) in rows.Select((row, index) => (row, index)))
                for (var click = 1; click <= 2; click++)
                {
                    // The first card is Start Recording.
                    probe.Window.GetVisualDescendants().OfType<Button>().Where(button => button.Classes.Contains("stepRow"))
                        .ElementAt(index + 1).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    probe.Expect($"{card}, click {click}: page opened", ReferenceEquals(probe.Shell.CurrentPage, page), true);
                    await GoHome();
                    probe.Expect($"{card}, click {click}: ticked", isDone(), done);
                }
        }

        async Task GoHome() { probe.GoTo("home"); await MainWindowProbeContext.Settle(700); }
    });
}
