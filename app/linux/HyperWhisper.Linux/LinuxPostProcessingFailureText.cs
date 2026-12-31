using HyperWhisper.CloudPostProcessing;
using HyperWhisper.Linux.Localization;
using HyperWhisper.PortableApplication.Transcription;

namespace HyperWhisper.Linux;

/// <summary>
/// Says that a clean-up did not run, why, and that the text was kept (macOS
/// <c>postProcessingPreflightToastMessage</c>). The code decides the message's button.
/// </summary>
internal static class LinuxPostProcessingFailureText
{
    public static (string Code, string Message) Describe(PostProcessingFailure failure, AvaloniaLocalizationBridge text)
    {
        var mode = failure.Mode;
        var reason = failure.Code.StartsWith("postprocessing.", StringComparison.Ordinal)
            ? failure.Code["postprocessing.".Length..] : failure.Code;
        if (mode.PostProcessingMode == 2)
            return reason is "modelunavailable" or "model_invalid"
                ? ("postprocessing.model_missing", text.Format("linux.postProcessing.failed.notInstalled",
                    string.IsNullOrWhiteSpace(mode.LocalPostProcessingModel) ? "GGUF" : mode.LocalPostProcessingModel))
                : reason == "rejectedresponse" ? General() : (failure.Code, text.GetRequired("linux.postProcessing.failed.local"));

        _ = LinuxPostProcessingRouter.TryResolveProvider(mode.PostProcessingProvider, out var provider, out _);
        var isCloud = provider == CloudPostProcessingProvider.HyperWhisperCloud;
        var name = ProviderName(provider, text);
        return reason switch
        {
            "cloud_account_required" => (failure.Code, text.GetRequired("postprocessing.error.apiKeyNotSet")),
            "missingcredential" => (failure.Code, text.GetRequired("postprocessing.error.apiKeyNotSet")),
            "unauthorized" => (isCloud ? "postprocessing.cloud_account_rejected" : "postprocessing.credential_rejected",
                text.Format("linux.postProcessing.failed.unauthorized", name)),
            "quotaexceeded" when isCloud => ("postprocessing.cloud_account_credits", text.GetRequired("errors.insufficientCredits")),
            "unreachable" or "timedout" => (failure.Code, text.Format("linux.postProcessing.failed.unreachable", name)),
            "providerunavailable" or "custom_endpoint_missing" =>
                (failure.Code, text.Format("linux.postProcessing.failed.unavailable", name)),
            _ => General(),
        };

        (string, string) General() => (failure.Code, text.GetRequired("postprocessing.error.failed"));
    }

    private static string ProviderName(CloudPostProcessingProvider provider, AvaloniaLocalizationBridge text) => provider switch
    {
        CloudPostProcessingProvider.OpenAi => "OpenAI",
        CloudPostProcessingProvider.Custom => text.GetRequired("provider.custom"),
        CloudPostProcessingProvider.HyperWhisperCloud => "HyperWhisper Cloud",
        _ => provider.ToString(),
    };
}
