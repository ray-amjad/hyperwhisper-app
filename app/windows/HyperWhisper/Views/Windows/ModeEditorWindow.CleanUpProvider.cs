// The notes under clean-up with "Your provider": the key does not work, and where the text goes.

using System.Windows;
using System.Windows.Controls;
using HyperWhisper.Localization;
using HyperWhisper.Models;
using HyperWhisper.Services;

namespace HyperWhisper.Views.Windows;

public partial class ModeEditorWindow
{
    private PostProcessingProvider _checkedCleanUpProvider = PostProcessingProvider.None;
    private bool _cleanUpKeyRefused;

    /// <summary>The built-in provider clean-up runs on with the user's own key, else None.</summary>
    private PostProcessingProvider OwnCleanUpProvider()
    {
        if (PostProcessingCheck.IsChecked != true || SelectedPostProcessingSource() != "yourprovider")
            return PostProcessingProvider.None;
        var tag = (PostProcessingProviderCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        if (string.IsNullOrEmpty(tag) || CustomPostProcessingEndpoint.IsCustomProviderString(tag))
            return PostProcessingProvider.None;
        var provider = PostProcessingProviderExtensions.FromString(tag);
        return provider.RequiresApiKey() ? provider : PostProcessingProvider.None;
    }

    private void StartCleanUpProviderNotes()
    {
        CloudProviderHealthService.Instance.PostProcessingProviderStatusChanged += OnCleanUpKeyChecked;
        Closed += (_, _) =>
            CloudProviderHealthService.Instance.PostProcessingProviderStatusChanged -= OnCleanUpKeyChecked;
        UpdateCleanUpProviderNotes();
    }

    /// <summary>Shows the notes for the provider picked now, and checks its key once.</summary>
    private async void UpdateCleanUpProviderNotes()
    {
        var provider = OwnCleanUpProvider();
        if (provider != _checkedCleanUpProvider)
        {
            _checkedCleanUpProvider = provider;
            _cleanUpKeyRefused = false;
        }

        ShowCleanUpProviderNotes();
        if (provider == PostProcessingProvider.None || !ApiKeyService.Instance.HasApiKey(provider)) return;

        try
        {
            await CloudProviderHealthService.Instance.RefreshAsync(provider);
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"ModeEditorWindow: A key check failed ({ex.GetType().Name})");
        }
    }

    private void ShowCleanUpProviderNotes()
    {
        var provider = _checkedCleanUpProvider;
        if (provider != PostProcessingProvider.None)
        {
            _cleanUpKeyRefused = CleanUpProviderNotes.Refused(
                _cleanUpKeyRefused, CloudProviderHealthService.Instance.GetStatus(provider));
        }

        var notes = CleanUpProviderNotes.For(
            provider != PostProcessingProvider.None,
            provider != PostProcessingProvider.None && ApiKeyService.Instance.HasApiKey(provider),
            _cleanUpKeyRefused);

        CleanUpKeyWarning.Visibility = notes.NeedsKey ? Visibility.Visible : Visibility.Collapsed;
        CleanUpPrivacyNote.Visibility = notes.Privacy ? Visibility.Visible : Visibility.Collapsed;
        CleanUpKeyWarningText.Text = notes.NeedsKey ? Loc.S("modes.provider.needsKey", provider.ToDisplayName()) : "";
        CleanUpPrivacyText.Text = notes.Privacy ? Loc.S("modes.postProcessing.privacyNotice", provider.ToDisplayName()) : "";
    }

    private void OnCleanUpKeyChecked(object? sender, PostProcessingProvider provider) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (provider == _checkedCleanUpProvider) ShowCleanUpProviderNotes();
        });

    private void ManageKeys_Click(object sender, RoutedEventArgs e)
    {
        ApiKeyManagerDialog.Show(this);

        // The key may be another one now: what was known about the old one is over.
        _checkedCleanUpProvider = PostProcessingProvider.None;
        UpdateCleanUpProviderNotes();
        UpdateApiKeyWarning(SelectedProviderType());
    }
}
