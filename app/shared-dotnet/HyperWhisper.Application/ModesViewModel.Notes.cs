namespace HyperWhisper.PortableApplication.ViewModels;

// Small texts of the editor that follow the form: the prompt counter and the privacy line.
public sealed partial class ModesViewModel
{
    /// <summary>The most characters Persistent Instructions keeps, on every platform (#1488).</summary>
    public const int UserSystemPromptLimit = 8000;

    /// <summary>"1,204 / 8,000". The box cuts at the limit, so the count shows that a paste was cut.</summary>
    public string UserSystemPromptCounter => $"{UserSystemPrompt.Length:N0} / {UserSystemPromptLimit:N0}";
    public bool IsUserSystemPromptFull => UserSystemPrompt.Length >= UserSystemPromptLimit;

    /// <summary>
    /// The provider the text goes to when the user's own key cleans it up, else null. HyperWhisper Cloud,
    /// on-device clean-up and an endpoint the user typed have no company to name.
    /// </summary>
    public string? PrivacyNoticeProvider => ShowPostProcessingProviderPanel && !ShowCustomEndpointPanel
        ? PostProcessingProviderRow : null;
}
