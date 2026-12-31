// The status line of each key: masked key, and what the provider last said about it.

using System.Windows;
using System.Windows.Controls;
using HyperWhisper.Localization;
using HyperWhisper.Models;
using HyperWhisper.Services;

namespace HyperWhisper.Views.Pages.Settings;

public partial class ApiKeysSettingsPage
{
    private sealed record KeyLine(PostProcessingProvider Post, TranscriptionApiKeyType? KeyType)
    {
        /// <summary>The line as last written here. The box shows the plain key instead after "Show".</summary>
        public string Text { get; set; } = "";
    }

    private readonly Dictionary<TextBlock, KeyLine> _keyLines = [];

    private void UpdateKeyStatus(PostProcessingProvider provider, TextBlock statusText)
    {
        var hasKey = ApiKeyService.Instance.HasApiKey(provider);
        ShowKeyLine(
            new KeyLine(provider, null),
            statusText,
            hasKey ? ApiKeyService.Instance.GetMaskedApiKey(provider) : null,
            CloudProviderHealthService.Instance.GetStatus(provider),
            canBeChecked: true);
    }

    private void UpdateKeyStatus(TranscriptionApiKeyType keyType, TextBlock statusText)
    {
        var provider = keyType.ToCloudTranscriptionProvider();
        var hasKey = ApiKeyService.Instance.HasApiKey(keyType);
        ShowKeyLine(
            new KeyLine(PostProcessingProvider.None, keyType),
            statusText,
            hasKey ? ApiKeyService.Instance.GetMaskedApiKey(keyType) : null,
            CloudProviderHealthService.Instance.GetStatus(provider),
            provider.SupportsKeyHealthProbe());
    }

    private void ShowKeyLine(
        KeyLine line, TextBlock statusText, string? maskedKey, ProviderHealth health, bool canBeChecked)
    {
        if (maskedKey == null)
        {
            line.Text = Loc.S("provider.status.notConfigured");
            statusText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        }
        else
        {
            var (noteKey, brush) = StoredKeyStatus.For(health, canBeChecked);
            line.Text = $"{Loc.S("provider.status.configured", maskedKey)} · {Loc.S(noteKey)}";
            statusText.SetResourceReference(TextBlock.ForegroundProperty, brush);
        }

        statusText.Text = line.Text;
        _keyLines[statusText] = line;
    }

    /// <summary>Follows key checks while the page is shown, and checks each stored key once.</summary>
    private void StartKeyChecks()
    {
        var health = CloudProviderHealthService.Instance;
        StopKeyChecks();
        health.PostProcessingProviderStatusChanged += OnPostKeyChecked;
        health.TranscriptionProviderStatusChanged += OnTranscriptionKeyChecked;

        foreach (var line in _keyLines.Values.Distinct().ToList())
        {
            if (line.KeyType is { } type)
            {
                var provider = type.ToCloudTranscriptionProvider();
                if (provider.SupportsKeyHealthProbe() && ApiKeyService.Instance.HasApiKey(type))
                    RunKeyCheck(() => health.RefreshAsync(provider));
            }
            else if (ApiKeyService.Instance.HasApiKey(line.Post))
            {
                RunKeyCheck(() => health.RefreshAsync(line.Post));
            }
        }
    }

    private void StopKeyChecks()
    {
        CloudProviderHealthService.Instance.PostProcessingProviderStatusChanged -= OnPostKeyChecked;
        CloudProviderHealthService.Instance.TranscriptionProviderStatusChanged -= OnTranscriptionKeyChecked;
    }

    private static async void RunKeyCheck(Func<Task<ProviderHealth>> check)
    {
        try
        {
            await check();
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"ApiKeysSettingsPage: A key check failed ({ex.GetType().Name})");
        }
    }

    private void OnPostKeyChecked(object? sender, PostProcessingProvider provider) =>
        Dispatcher.BeginInvoke(() => RefreshKeyLines(line => line.KeyType == null && line.Post == provider));

    private void OnTranscriptionKeyChecked(object? sender, CloudTranscriptionProvider provider) =>
        Dispatcher.BeginInvoke(() => RefreshKeyLines(line => line.KeyType?.ToCloudTranscriptionProvider() == provider));

    private void RefreshKeyLines(Func<KeyLine, bool> changed)
    {
        foreach (var (statusText, line) in _keyLines.ToList())
        {
            // After "Show" the line holds the plain key: leave it.
            if (!changed(line) || statusText.Text != line.Text) continue;
            if (line.KeyType is { } type) UpdateKeyStatus(type, statusText);
            else UpdateKeyStatus(line.Post, statusText);
        }
    }
}
