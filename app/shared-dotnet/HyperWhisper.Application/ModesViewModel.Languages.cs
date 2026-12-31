namespace HyperWhisper.PortableApplication.ViewModels;

// The Language picker: the names of the languages the chosen model knows.
public sealed partial class ModesViewModel
{
    private IReadOnlyList<string>? _languages;
    private IReadOnlyList<string>? _languagesBase;
    // A saved code the model's list does not hold. It stays visible until the model changes, so
    // opening a mode never rewrites its language behind the user's back.
    private string? _pinnedLanguage;

    private IReadOnlyList<string> ModelLanguages => IsOnDeviceSource
        ? ModeLanguages.ForLocalModel(_transcriptionModel)
        : IsHwCloudSource
            ? ModeLanguages.ForCloudModel(ModeLanguages.VendorForTier(_cloudAccuracyTier), CloudLanguageModel)
            : ModeLanguages.ForCloudModel(ModeLanguages.VendorForMode(_cloudProvider), _transcriptionModel);

    // Medical Mode narrows the languages, and the models catalog lists it as its own model.
    private string? CloudLanguageModel => ShowMedicalDomain && _cloudDomain == "medical"
        ? $"{CloudTierModel}-medical" : CloudTierModel;

    /// <summary>The picker's rows. The same instance until the model, or the pinned code, changes.</summary>
    public IReadOnlyList<string> Languages
    {
        get
        {
            var rows = ModelLanguages;
            if (_languages is not null && ReferenceEquals(rows, _languagesBase)) return _languages;
            if (!_loadingEditor && !ReferenceEquals(rows, _languagesBase)) _pinnedLanguage = null;
            _languagesBase = rows;
            return _languages = _pinnedLanguage is null ? rows : [.. rows, _pinnedLanguage];
        }
    }

    /// <summary>
    /// The picked row. A ComboBox writes null while its list is replaced, and a hidden one may write
    /// at any time; neither is a choice.
    /// </summary>
    public string? SelectedLanguage
    {
        get => ModeLanguages.Find(Languages, _language) ?? (_pinnedLanguage is null ? null : _language);
        set { if (!string.IsNullOrEmpty(value) && ShowLanguagePicker) Language = value; }
    }

    /// <summary>The model only transcribes English, so there is no language to pick.</summary>
    public bool IsEnglishOnlyModel => !IsDictation && ModelLanguages is [ModeLanguages.English];
    public bool ShowLanguagePicker => !IsDictation && !IsEnglishOnlyModel;

    /// <summary>
    /// Moves the language onto the new model's list. The list is announced first, while the old
    /// language is still in place; <see cref="NormalizeCloudModel"/> explains why.
    /// </summary>
    private void NormalizeLanguage()
    {
        if (_loadingEditor || IsDictation) return;
        if (ModeLanguages.Find(ModelLanguages, _language) is not null) return;
        // The saved code of a mode whose model has not changed.
        if (_pinnedLanguage is not null && ReferenceEquals(_languagesBase, ModelLanguages)) return;
        Notify(nameof(Languages));
        Language = IsEnglishOnlyModel ? ModeLanguages.English : ModeLanguages.Automatic;
    }

    /// <summary>After a load or a restore: keep a code the model does not list as an extra row.</summary>
    private void ApplyLoadedLanguage()
    {
        _pinnedLanguage = IsDictation || IsEnglishOnlyModel || ModeLanguages.Find(ModelLanguages, _language) is not null
            ? null : _language;
        _languagesBase = ModelLanguages;
        _languages = null;
    }
}
