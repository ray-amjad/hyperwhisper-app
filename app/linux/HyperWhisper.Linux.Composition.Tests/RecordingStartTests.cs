using Avalonia.Controls;
using HyperWhisper.Data.Entities;
using HyperWhisper.Linux;
using HyperWhisper.Linux.Overlay;
using HyperWhisper.ModelReadiness;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Persistence;

/// <summary>What is checked before the microphone opens, and what a change during a recording does.</summary>
static class RecordingStartTests
{
    public const string ProbeArgument = "--probe-recording-start";

    public static async Task CloudModeIsRefusedFirst()
    {
        var reads = new List<string>();
        LinuxCloudStartGate Gate(ReadinessState key, bool online) => new(
            account => { reads.Add(account); return Task.FromResult(key); }, name => name + " {0}", name => name.ToUpperInvariant(), () => online);
        Mode Cloud(string provider) => new() { ProviderType = "cloud", CloudProvider = provider };

        var offline = await Gate(ReadinessState.MissingCredential, online: false).CheckAsync(Cloud("openai"));
        Check(offline.Error?.Code == LinuxCloudStartGate.OfflineCode && reads.Count == 0, "offline was not named first");
        Check(offline.Error!.Message.StartsWith("alerts.api.internet.offline", StringComparison.Ordinal), "offline has another text");
        var noKey = await Gate(ReadinessState.MissingCredential, online: true).CheckAsync(Cloud("openai"));
        Check(noKey.Error is { Code: LinuxCloudStartGate.MissingKeyCode, Message: "linux.home.apiKey.missing OPENAI" }
            && reads.Single() == "OpenAIApiKey", $"a missing key gave {noKey.Error}");
        Check(MainWindow.ClassifyErrorToastAction(noKey.Error!.Code) == LinuxErrorToastAction.ApiKeys, "the message does not open the keys");
        var noAccount = await Gate(ReadinessState.MissingCredential, online: true).CheckAsync(Cloud("hyperwhisper"));
        Check(MainWindow.ClassifyErrorToastAction(noAccount.Error!.Code) == LinuxErrorToastAction.CloudSettings, "a missing account opens another page");

        Check((await Gate(ReadinessState.Unknown, online: true).CheckAsync(Cloud("openai"))).IsSuccess, "a mode with a key was refused");
        Check((await Gate(ReadinessState.MissingCredential, online: true).CheckAsync(Cloud("someone-new"))).IsSuccess, "an unknown provider was refused");
        Check((await Gate(ReadinessState.MissingCredential, online: false)
            .CheckAsync(new Mode { ProviderType = "local", PostProcessingMode = 1 })).IsSuccess, "a missing clean-up key stopped a local mode");
        var hung = new LinuxCloudStartGate(_ => new TaskCompletionSource<ReadinessState>().Task, name => name, name => name, () => true);
        Check((await hung.CheckAsync(Cloud("openai")).WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess, "a locked key store stopped the recording");
    }

    public static Task RefusalNeverOpensTheMicrophone()
    {
        var overlay = new StatusTestOverlay();
        return RecordingStatusAfterStopTests.RunWithApiAsync(async (_, session, interaction, _, _, database) =>
        {
            var codes = new List<string>();
            interaction.OperationFailed += (_, error) => codes.Add(error.Code);
            session.CheckMode = _ => Task.FromResult(PlatformResult.Failure(LinuxCloudStartGate.OfflineCode, "offline"));
            var before = StatusTestRecorder.LastPath;
            await interaction.StartRecordingAsync();
            Check(!session.IsActive && StatusTestRecorder.LastPath == before, "the microphone opened for a mode that cannot work");
            Check(codes.SequenceEqual([LinuxCloudStartGate.OfflineCode])
                && overlay.Failure?.Error == LinuxRecordingOverlayError.ProviderUnavailable, "the refusal was not shown once");
            session.CheckMode = _ => Task.FromResult(PlatformResult.Success());
            await interaction.StartRecordingAsync();
            await interaction.StopRecordingAsync();
            Check((await new HistoryRepository(database).ListAsync()).Count() == 1, "the next recording did not work");
        }, overlay: overlay);
    }

    public static Task WaitsForAMicrophoneAfterSleep()
    {
        StatusTestDevices.Connected = false;
        return Run();

        static async Task Run()
        {
            try
            {
                await RecordingStatusAfterStopTests.RunWithApiAsync(async (shell, session, interaction, _, _, _) =>
                {
                    Check(shell.Recording!.SelectedAudioDevice is null, "the test began with a microphone");
                    var start = interaction.StartRecordingAsync();
                    await Task.Delay(500);
                    Check(!start.IsCompleted, "the recording was refused at once");
                    StatusTestDevices.Connected = true;
                    await start.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(session.IsActive && session.ActiveMicrophoneName == "Test microphone", "the microphone that came back was not used");
                    await interaction.ConfirmCancelRecordingAsync();
                });
            }
            finally { StatusTestDevices.Connected = true; }
        }
    }

    public static Task ModeChangeCountsForThisRecording() =>
        RecordingStatusAfterStopTests.RunWithApiAsync(async (shell, _, interaction, _, _, database) =>
        {
            var second = new Mode { Name = "Second", Language = "fr" };
            await new ModeRepository(database).UpsertAsync(second);
            await interaction.StartRecordingAsync();
            shell.Modes.Selected = second;
            await interaction.StopRecordingAsync();
            var saved = (await new HistoryRepository(database).ListAsync()).Single();
            Check(saved.ModeId == second.Id, "the recording kept the mode it began with");
        });

    /// <summary>The child half: the real window.</summary>
    public static int RunProbe() => MainWindowProbe.Run(async probe =>
    {
        var root = Path.Combine(probe.Services.Paths.DataDirectory, "..", "chosen");
        var chosen = Path.GetFullPath(root);
        probe.Shell.Settings.RecordingsDirectory = chosen;
        probe.Expect("a newly chosen folder counts at once", probe.Services.Paths.RecordingsDirectory, chosen);
        probe.Shell.Settings.PushToTalkMode = "Modifier";
        probe.GoTo("shortcuts");
        await MainWindowProbeContext.Settle();
        var picker = probe.Named<ComboBox>("SettingsPushToTalkModifier");
        picker.SelectedItem = picker.Items.OfType<ComboBoxItem>().FirstOrDefault(item => item.Tag as string == "Control");
        await MainWindowProbeContext.Settle(900);
        probe.Expect("Ctrl alone is a push-to-talk key",
            probe.Private<HyperWhisper.Linux.Platform.Desktop.LinuxInteractionCoordinator>("_interaction") is { } interaction
                ? ((HyperWhisper.Linux.Platform.Desktop.LinuxInteractionConfiguration)interaction.GetType()
                    .GetField("_configuration", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(interaction)!).PushToTalk.Modifier : null,
            (ModifierSide?)ModifierSide.Control);
    });

    public static Task RealWindow() => XvfbProbe.RunAsync(ProbeArgument, "the recording start probe", "en", "1440x900");

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
