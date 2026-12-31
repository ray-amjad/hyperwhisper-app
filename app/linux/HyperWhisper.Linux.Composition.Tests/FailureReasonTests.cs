using System.Globalization;
using HyperWhisper.Data.Entities;
using HyperWhisper.Linux;
using HyperWhisper.Linux.Localization;
using HyperWhisper.Linux.Overlay;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.PortableApplication.ViewModels;

/// <summary>A failure says its reason, and one the user can fix brings the button to that page.</summary>
static class FailureReasonTests
{
    public static async Task FixableFailureKeepsItsButton()
    {
        foreach (var (cause, action) in new[]
        {
            (PortableTranscriptionFailureCause.ApiKey, LinuxErrorToastAction.ApiKeys),
            (PortableTranscriptionFailureCause.CloudAccount, LinuxErrorToastAction.CloudSettings),
            (PortableTranscriptionFailureCause.ModelNotDownloaded, LinuxErrorToastAction.ModelLibrary),
            (PortableTranscriptionFailureCause.None, LinuxErrorToastAction.None),
        })
            await RecordingStatusAfterStopTests.RunAsync(new FakeTextInjection(), async (_, session, _) =>
            {
                Check((await session.StartAsync(InteractionRecordingKind.Batch)).IsSuccess, "the recording did not start");
                var stopped = await session.StopAsync();
                var code = stopped.Result.Error?.Code ?? "";
                Check(MainWindow.ClassifyErrorToastAction(code) == action, $"{cause} ended as '{code}', without its {action} button");
            }, transcription: PortableTranscriptionResult.Failed(
                PortableTranscriptionErrorCode.BackendUnavailable, "refused", "test", cause));
    }

    public static Task CleanUpFailureSaysWhy()
    {
        using var text = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("en"));
        var cloud = new Mode { PostProcessingMode = 1, PostProcessingProvider = "openai" };
        var account = new Mode { PostProcessingMode = 1, PostProcessingProvider = "hyperwhisper" };
        var local = new Mode { PostProcessingMode = 2, LocalPostProcessingModel = "qwen" };
        foreach (var (mode, reason, action, words) in new[]
        {
            (cloud, "postprocessing.unauthorized", LinuxErrorToastAction.ApiKeys, "OpenAI rejected your API key"),
            (cloud, "postprocessing.unreachable", LinuxErrorToastAction.None, "Couldn't reach OpenAI"),
            (account, "postprocessing.quotaexceeded", LinuxErrorToastAction.CloudSettings, "credits"),
            (local, "postprocessing.modelunavailable", LinuxErrorToastAction.ModelLibrary, "qwen isn't installed"),
        })
        {
            var (code, message) = LinuxPostProcessingFailureText.Describe(new(reason, "", mode), text);
            Check(message.Contains(words, StringComparison.OrdinalIgnoreCase), $"{reason} reads '{message}'");
            Check(MainWindow.ClassifyErrorToastAction(code) == action, $"{reason} became '{code}', without its {action} button");
        }
        return Task.CompletedTask;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
