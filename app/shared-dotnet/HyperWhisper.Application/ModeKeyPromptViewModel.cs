using HyperWhisper.ModelReadiness;
using HyperWhisper.PortableApplication.Persistence;

namespace HyperWhisper.PortableApplication.ViewModels;

/// <summary>
/// Home's "Add your OpenAI API key to enable the selected mode." The macOS rule
/// (HomeView.shouldShowAPIKeyPrompt): the selected mode transcribes through the user's own provider and
/// that provider has no key. A missing clean-up key does not stop a dictation, so it is not named here.
/// </summary>
public sealed class ModeKeyPromptViewModel : ViewModelBase
{
    private readonly ModesViewModel _modes;
    private readonly ModelReadinessService _readiness;
    private int _reads;
    private string? _provider;

    public ModeKeyPromptViewModel(ModesViewModel modes, ModelReadinessService readiness)
    {
        _modes = modes ?? throw new ArgumentNullException(nameof(modes));
        _readiness = readiness ?? throw new ArgumentNullException(nameof(readiness));
        _modes.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(ModesViewModel.Selected) or null) _ = RefreshAsync(); };
        // A saved edit of the selected mode replaces its row and leaves Selected as it was.
        _modes.Items.CollectionChanged += (_, _) => _ = RefreshAsync();
    }

    /// <summary>The provider that needs a key, by the id the provider picker uses, or null.</summary>
    public string? Provider
    {
        get => _provider;
        private set { if (Set(ref _provider, value)) Notify(nameof(IsVisible)); }
    }
    public bool IsVisible => Provider is not null;
    public string? CredentialAccount => Provider is { } provider ? UnifiedModelCatalog.CredentialAccountFor(provider) : null;

    /// <summary>Reads the key store again. The newest read wins, and a store that cannot be read shows nothing.</summary>
    public async Task RefreshAsync()
    {
        var read = ++_reads;
        var provider = ProviderOfSelectedMode();
        if (provider is null) { Provider = null; return; }
        // The read can take seconds, and the button must not open the previous mode's provider.
        if (Provider != provider) Provider = null;
        ReadinessState state;
        try
        {
            // Off the UI thread: the store read is synchronous, and Secret Service can take seconds.
            state = await Task.Run(async () =>
                await _readiness.KnownKeyStateAsync(UnifiedModelCatalog.CredentialAccountFor(provider)));
        }
        catch (Exception) { return; }
        if (read == _reads) Provider = state == ReadinessState.MissingCredential ? provider : null;
    }

    private string? ProviderOfSelectedMode()
    {
        // The pick a dictation makes.
        var mode = _modes.Selected ?? _modes.Items.FirstOrDefault(item => item.IsDefault) ?? _modes.Items.FirstOrDefault();
        if (mode is null || !string.Equals(mode.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase)) return null;
        var id = LegacyCloudProviderFold.TryFold(mode.CloudProvider, mode.CloudAccuracyTier, out var folded, out _)
            ? folded : mode.CloudProvider;
        // HyperWhisper Cloud needs an account, not a provider key.
        return _modes.CloudProviders.FirstOrDefault(item => string.Equals(item, id, StringComparison.OrdinalIgnoreCase)
            && UnifiedModelCatalog.CredentialAccountFor(item) != "LicenseKey");
    }
}
