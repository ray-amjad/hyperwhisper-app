using System.Globalization;
using HyperWhisper.SharedCore;

namespace HyperWhisper.PortableApplication.ViewModels;

// What the editor tells the user about the chosen cloud transcription model: cost and limits.
public sealed partial class ModesViewModel
{
    /// <summary>The company of the engine every new mode starts on (ElevenLabs Scribe v2).</summary>
    public static string? RecommendedCloudVendor => GroupForTier("elevenLabsScribeV2")?.VendorKey;

    private SharedCoreBridge.CloudSttVendorModel? CloudTierModelRow => !IsHwCloudSource
        ? null
        : GroupForTier(_cloudAccuracyTier)?.Models.FirstOrDefault(model =>
            string.Equals(model.TierId, _cloudAccuracyTier, StringComparison.OrdinalIgnoreCase)
            && string.Equals(model.ModelId, CloudTierModel, StringComparison.Ordinal));

    /// <summary>
    /// The HyperWhisper Cloud model's credits for one minute, as macOS prints them: "8.3", "17".
    /// Null when the catalog has no price, so the editor never shows "~0.0 credits/min".
    /// </summary>
    public string? CloudCreditsPerMinute
    {
        get
        {
            if (CloudTierModelRow is not { } row) return null;
            var credits = SharedCoreBridge.CloudSttCreditsPerMinute(row.TierId, row.ModelId);
            return credits > 0 ? credits.ToString(credits >= 10 ? "F0" : "F1", CultureInfo.CurrentCulture) : null;
        }
    }

    public bool ShowCloudCredits => CloudCreditsPerMinute is not null;
    public bool CloudModelIsPreview => CloudTierModelRow is { PreviewStatus: true };
    public bool CloudModelLacksVocabulary => CloudTierModelRow is { SupportsCustomVocabulary: false };
    /// <summary>Medical Mode is billed on top of the model's rate.</summary>
    public bool ShowMedicalAddOnNote => ShowCloudCredits && ShowMedicalDomain && _cloudDomain == "medical";

    /// <summary>The API key model's sentence and price, or null when there is nothing to say.</summary>
    public string? CloudModelNote => IsYourProviderSource
        && CloudModelNotes.For(_cloudProvider, _transcriptionModel) is { Text: { Length: > 0 } text } ? text : null;
    public bool ShowCloudModelNote => CloudModelNote is not null;
    public bool IsPopularCloudModel(string? modelId) => CloudModelNotes.For(_cloudProvider, modelId) is { IsPopular: true };

    /// <summary>
    /// The chosen model ignores custom vocabulary (macOS showVocabularyUnsupportedNotice). On-device
    /// models never raise it here: Whisper takes the words as a prompt, and the Parakeet engine's text
    /// is corrected towards them afterwards.
    /// </summary>
    public bool ShowVocabularyUnsupportedWarning => IsHwCloudSource
        ? CloudModelLacksVocabulary
        : IsYourProviderSource && ModeLanguages.VendorForMode(_cloudProvider) is { } vendor
            && SharedCoreBridge.SharedModelSupportsVocabulary(vendor.CatalogKey, _transcriptionModel) == false;

    private void NotifyModelInfo()
    {
        Notify(nameof(CloudCreditsPerMinute)); Notify(nameof(ShowCloudCredits));
        Notify(nameof(CloudModelIsPreview)); Notify(nameof(CloudModelLacksVocabulary));
        Notify(nameof(ShowMedicalAddOnNote));
        Notify(nameof(CloudModelNote)); Notify(nameof(ShowCloudModelNote));
        Notify(nameof(ShowVocabularyUnsupportedWarning));
    }
}
