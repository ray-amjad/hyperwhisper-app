// MAIN VIEW MODEL - MISSING API KEY
// Home's banner for a selected mode whose speech provider has no key.

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HyperWhisper.Localization;
using HyperWhisper.Models;
using HyperWhisper.Services.AppShell;

namespace HyperWhisper.ViewModels;

public partial class MainViewModel
{
    [ObservableProperty] private bool _hasMissingApiKey;
    [ObservableProperty] private string _missingApiKeyMessage = "";

    /// <summary>Runs with every model status refresh, so a mode, key or licence change moves it.</summary>
    private void UpdateMissingApiKey()
    {
        var mode = SelectedMode;
        var provider = CloudTranscriptionProviderExtensions.FromModeCloudProvider(mode?.CloudProvider);
        var isCloudMode = mode?.ProviderType == "cloud";
        var needsOwnKey = isCloudMode && provider.RequiresApiKey();

        var missing = MissingKeyNotice.Provider(
            isCloudMode,
            needsOwnKey,
            hasKey: needsOwnKey && ModelStatusApiKeys.HasApiKey(provider),
            // The company, as the mode card and the status bar name it.
            CurrentTranscriptionLabel?.VendorName is { Length: > 0 } vendor ? vendor : provider.GetDisplayName());

        MissingApiKeyMessage = missing == null ? "" : Loc.S("home.api.keys.missing.single", missing);
        HasMissingApiKey = missing != null;
    }

    /// <summary>Opens the Model Library with its API keys window, where the key is added.</summary>
    [RelayCommand]
    private void AddMissingApiKey()
    {
        ShouldOpenModelLibraryApiKeys = true;
        CurrentPage = NavigationPage.ModelLibrary;
    }
}
