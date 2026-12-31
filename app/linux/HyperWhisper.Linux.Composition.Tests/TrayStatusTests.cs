using HyperWhisper.Linux;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.PortableApplication.Transcription;

static class TrayStatusTests
{
    public static Task StatusFollowsTheApp()
    {
        foreach (var (state, fileRuns, expected) in new[]
        {
            (TranscriptionWorkflowState.Idle, false, TrayActivity.Idle),
            (TranscriptionWorkflowState.Recording, true, TrayActivity.Recording),
            (TranscriptionWorkflowState.Transcribing, false, TrayActivity.Processing),
            (TranscriptionWorkflowState.Completed, true, TrayActivity.Processing),
            (TranscriptionWorkflowState.Failed, false, TrayActivity.Idle),
        })
        {
            var actual = LinuxTrayStatusSource.Activity(state, fileRuns);
            if (actual != expected) throw new InvalidOperationException($"{state} beside a file ({fileRuns}) shows {actual}");
        }
        // Every text the tray asks for exists, in the app's own language.
        using (var german = new HyperWhisper.Linux.Localization.AvaloniaLocalizationBridge(System.Globalization.CultureInfo.GetCultureInfo("de")))
        {
            var translated = new LinuxTrayStatusSource(german.GetRequired)
                .Create(TranscriptionWorkflowState.Idle, false, "", "1.18.0", rightToLeft: false);
            if (translated.Labels["sidebar.settings"] != "Einstellungen")
                throw new InvalidOperationException($"the German tray reads {translated.Labels["sidebar.settings"]}");
        }
        var status = new LinuxTrayStatusSource(key => key == "menu.version.label" ? "Version {0}" : key)
            .Create(TranscriptionWorkflowState.Idle, false, "Ctrl+Alt", "1.18.0", rightToLeft: false);
        if (status.Version != "Version 1.18.0" || status.Labels.Count != TrayStatus.LabelKeys.Count || status.Icon is not null)
            throw new InvalidOperationException($"the idle status reads {status}");
        return Task.CompletedTask;
    }
}
