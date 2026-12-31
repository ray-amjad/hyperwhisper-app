using HyperWhisper.SharedCore;

namespace HyperWhisper.ModelReadiness;

/// <summary>
/// The Model Library's language filter, as macOS' LibraryLanguageFilter: one entry per language with
/// regions and scripts folded in, popular ones first, and a match on that folded code. Each cloud
/// model answers with its own list from models-catalog.json, not with its provider's union.
/// </summary>
public static class ModelLanguageFilter
{
    // Provider tables write Norwegian and Filipino in codes the picker does not list.
    private static readonly Dictionary<string, string> PickerCodes =
        new(StringComparer.OrdinalIgnoreCase) { ["nb"] = "no", ["nn"] = "no", ["fil"] = "tl" };

    private static readonly Lazy<IReadOnlyList<PortableLanguage>> Choices = new(() => SharedCoreBridge.AllLanguages()
        // "taq" is a dialect only one provider writes; macOS leaves it out too.
        .Where(language => language.Code is not ("auto" or "taq"))
        .Select(language => Fold(language.Code)).Distinct(StringComparer.Ordinal)
        .Select(code => SharedCoreBridge.LanguageInfo(code) ?? new PortableLanguage(code, null)).ToArray());

    /// <summary>What the menu offers.</summary>
    public static IReadOnlyList<PortableLanguage> Languages => Choices.Value;

    public static string NameOf(string code) =>
        Languages.FirstOrDefault(language => language.Code == Fold(code))?.DisplayName ?? code;

    /// <summary>The entry a stored or older code belongs to, or null when the menu has none.</summary>
    public static string? Known(string? code) => string.IsNullOrWhiteSpace(code) ? null
        : Languages.FirstOrDefault(language => language.Code == Fold(code.Trim()))?.Code;

    /// <summary>True for every model that is not a speech model: the filter asks nothing of it.</summary>
    public static bool Supports(ModelCapability model, string? language)
    {
        if (string.IsNullOrWhiteSpace(language) || model.Workload != ModelWorkload.Voice) return true;
        return CodesOf(model) is not { } codes || codes.Contains(Fold(language));
    }

    /// <summary>The model's folded codes, or null when it speaks every language.</summary>
    private static HashSet<string>? CodesOf(ModelCapability model)
    {
        if (model.IsEnglishOnly) return ["en"];
        if (model.SupportsAllLanguages) return null;
        IReadOnlyList<string> codes = model.SupportedLanguages;
        if (model.Deployment == ModelDeployment.Cloud)
        {
            var vendor = CloudSttModelCatalog.ModelsCatalogProvider(model.ProviderId);
            if (SharedCoreBridge.SharedModelVoiceLanguageCodes(vendor, model.ModelId) is { } own) codes = own;
            else if (SharedCoreBridge.SharedModelsListVoiceModel(vendor, model.ModelId)) return null;
        }
        return codes.Count == 0 ? null : codes.Select(Fold).ToHashSet(StringComparer.Ordinal);
    }

    private static string Fold(string code)
    {
        var primary = SharedCoreBridge.NormalizeLanguageCode(code);
        return PickerCodes.GetValueOrDefault(primary, primary);
    }
}
