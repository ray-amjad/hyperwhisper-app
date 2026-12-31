using System.Globalization;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.ModelReadiness;
using HyperWhisper.PortableApplication.Transcription;

namespace HyperWhisper.Linux;

// What must be right before a recording begins, and what the computer must not do while one runs.
public partial class MainWindow
{
    /// <summary>From the constructor, when the recording session exists.</summary>
    private void AttachRecordingStart(TranscriptionWorkflow fileLane)
    {
        var providers = new OptionLabelConverter(_localization);
        _recordingSession.CheckMode = new LinuxCloudStartGate(
            account => Task.FromResult(
                _platformServices.CredentialStore.Read("HyperWhisper", account) is { IsSuccess: true, Value: null or { Length: 0 } }
                    ? ReadinessState.MissingCredential : ReadinessState.Unknown),
            L,
            provider => providers.Convert(provider, typeof(string), "provider.", CultureInfo.CurrentUICulture) as string ?? provider)
            .CheckAsync;

        var awake = new LinuxSleepInhibitor();
        void Follow(object? sender, EventArgs e) => awake.Update(IsBusy(_workflow) || IsBusy(fileLane));
        _workflow.Changed += Follow;
        fileLane.Changed += Follow;
        Closed += (_, _) =>
        {
            _workflow.Changed -= Follow;
            fileLane.Changed -= Follow;
            awake.Dispose();
        };
    }

    private static bool IsBusy(TranscriptionWorkflow workflow) => workflow.Snapshot.State
        is TranscriptionWorkflowState.Recording or TranscriptionWorkflowState.Stopping
        or TranscriptionWorkflowState.Transcribing or TranscriptionWorkflowState.Retrying;
}
