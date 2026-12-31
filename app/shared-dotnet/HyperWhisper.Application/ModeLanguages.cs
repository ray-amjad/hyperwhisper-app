using HyperWhisper.ModelManagement;
using HyperWhisper.SharedCore;

namespace HyperWhisper.PortableApplication;

/// <summary>
/// The languages a mode can pick for the model it runs on, as macOS decides them
/// (LanguageSelectionView.allowedLanguageInfos): the model's own list first, then the list of its
/// HyperWhisper Cloud tier, then every language. Automatic comes first in each list. A model that
/// only knows English has one row, so its mode cannot ask for anything else.
/// </summary>
public static class ModeLanguages
{
    public const string Automatic = "auto";
    public const string English = "en";

    /// <summary>One cloud vendor under its three ids: the mode's, the models catalog's, the cloud tier's.</summary>
    public sealed record Vendor(string ModeId, string CatalogKey, string TierId);

    public static IReadOnlyList<Vendor> Vendors { get; } =
    [
        new("openai", "openai", "openaiWhisper"),
        new("groq", "groq", "groqWhisper"),
        new("elevenlabs", "elevenLabs", "elevenLabsScribeV2"),
        new("mistral", "mistral", "mistralVoxtral"),
        new("grok", "grok", "grokStt"),
        new("deepgram", "deepgram", "deepgramNova3"),
        new("assemblyai", "assemblyAI", "assemblyAI"),
        new("soniox", "soniox", "soniox"),
        new("gemini", "gemini", "gemini"),
        new("geminitranscribe", "geminiTranscribe", "geminiTranscribe"),
        new("meta", "meta", "metaMuse"),
        new("microsoftazurespeech", "microsoftAzureSpeech", "azureMaiTranscribe"),
    ];

    public static Vendor? VendorForMode(string? modeProvider) => Vendors.FirstOrDefault(vendor =>
        string.Equals(vendor.ModeId, modeProvider?.Trim(), StringComparison.OrdinalIgnoreCase));

    public static Vendor? VendorForTier(string? tierId) => Vendors.FirstOrDefault(vendor =>
        string.Equals(vendor.TierId, tierId?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Every language the shared catalog lists, Automatic first. Never empty.</summary>
    public static IReadOnlyList<string> All { get; } = LoadAll();

    private static readonly IReadOnlyList<string> EnglishOnly = [English];
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<string>> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> ForLocalModel(string? modelId) => Cache.GetOrAdd($"local/{modelId}", _ =>
    {
        var model = PortableModelCatalog.All.FirstOrDefault(item => item.Kind != ManagedModelKind.LocalLlm
            && string.Equals(item.Id, modelId?.Trim(), StringComparison.OrdinalIgnoreCase));
        return model is null ? All : model.IsEnglishOnly ? EnglishOnly : Matching(model.SupportedLanguages);
    });

    /// <param name="modelId">The model; <c>…-medical</c> for AssemblyAI's Medical Mode.</param>
    public static IReadOnlyList<string> ForCloudModel(Vendor? vendor, string? modelId) => vendor is null
        ? All
        : Cache.GetOrAdd($"cloud/{vendor.CatalogKey}/{modelId}", _ =>
        {
            try
            {
                return Matching(SharedCoreBridge.SharedModelVoiceLanguageCodes(vendor.CatalogKey, modelId)
                    ?? SharedCoreBridge.CloudSttPickerLanguageCodes(vendor.TierId));
            }
            catch (Exception)
            {
                return All; // No native core: offer every language rather than none.
            }
        });

    /// <summary>The row of <paramref name="languages"/> a stored code means, or null when it has none.</summary>
    public static string? Find(IReadOnlyList<string> languages, string? code)
    {
        var wanted = SharedCoreBridge.IsAutomaticLanguage(code) ? Automatic : code!.Trim().Replace('_', '-');
        return languages.FirstOrDefault(item => string.Equals(item, wanted, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The picker rows a model's codes allow. Catalogs hold primary subtags (<c>en</c>) or a vendor's
    /// locales (<c>nb-NO</c>); the picker also has region rows (<c>en-GB</c>), so both sides compare
    /// on the primary subtag, as macOS does.
    /// </summary>
    private static IReadOnlyList<string> Matching(IReadOnlyList<string>? codes)
    {
        if (codes is not { Count: > 0 }) return All;
        var allowed = codes.Select(Primary).ToHashSet(StringComparer.Ordinal);
        if (allowed.SetEquals([English])) return EnglishOnly;
        string[] rows = [Automatic, .. All.Where(code => code != Automatic && allowed.Contains(Primary(code)))];
        return rows.Length > 1 ? rows : All;
    }

    private static string Primary(string code) => code.Split('-', '_')[0].ToLowerInvariant() switch
    {
        "nb" => "no",
        "fil" => "tl",
        var primary => primary,
    };

    private static IReadOnlyList<string> LoadAll()
    {
        try
        {
            string[] rows = [Automatic, .. SharedCoreBridge.AllLanguages().Select(language => language.Code)
                .Where(code => !SharedCoreBridge.IsAutomaticLanguage(code))];
            return rows.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception)
        {
            return [Automatic, English];
        }
    }
}
