using HyperWhisper.ModelReadiness;
using HyperWhisper.PortableApplication.Persistence;

namespace HyperWhisper.PortableApplication.ViewModels;

/// <summary>The language filter outlives the app, as on macOS.</summary>
public sealed partial class ModelLibraryViewModel
{
    /// <summary>The macOS preference's name.</summary>
    public const string LanguageFilterKey = "modelLibraryLanguageFilter";

    /// <summary>Where the filter is kept. Null keeps it for the session only.</summary>
    public PortableSettingsService? Settings { get; init; }

    /// <summary>Reads the kept filter. The shell calls it once the settings file was read.</summary>
    public void RestoreLanguageFilter()
    {
        string? kept;
        try { kept = Settings?.Get<string>(LanguageFilterKey); }
        catch (System.Text.Json.JsonException) { return; }
        if (!string.IsNullOrWhiteSpace(kept)) LanguageFilter = kept;
    }

    private void RememberLanguageFilter()
    {
        if (Settings is null || (Settings.Get<string>(LanguageFilterKey) ?? string.Empty) == (_languageFilter ?? string.Empty)) return;
        Settings.Set(LanguageFilterKey, _languageFilter ?? string.Empty);
        // A failed save costs the memory of a filter; the filter itself works.
        _ = Settings.Save();
    }

    /// <summary>How many of the speech models the other filters leave speak the language.</summary>
    private string LanguageSummary()
    {
        if (_languageFilter is not { } language) return string.Empty;
        var speech = _allItems.Where(item => item.Capability.Workload == ModelWorkload.Voice && MatchesAllButLanguage(item)).ToArray();
        return $"{speech.Count(item => ModelLanguageFilter.Supports(item.Capability, language))} of {speech.Length} support {ModelLanguageFilter.NameOf(language)}";
    }
}
