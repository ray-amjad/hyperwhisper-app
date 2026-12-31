using HyperWhisper.ModelReadiness;

namespace HyperWhisper.PortableApplication.ViewModels;

// "<provider> needs a working key.": which "Your provider" picker names a vendor whose key is missing
// or was rejected. macOS: ModeEditorView+Catalog.swift currentProviderNeedsAttention.
public sealed partial class ModesViewModel
{
    private static readonly HashSet<string> KeyNoticeFieldNames =
        [nameof(ProviderType), nameof(CloudProvider), nameof(PostProcessingMode), nameof(PostProcessingProvider)];

    private readonly ModelReadinessService? _readiness;
    private readonly KeyNotice _transcriptionKeyNotice = new(nameof(TranscriptionProviderNeedingKey));
    private readonly KeyNotice _postProcessingKeyNotice = new(nameof(PostProcessingProviderNeedingKey));
    // This view model outlives the dialog and changes with every mode switch; only an open editor
    // may cost a credential-store read.
    private bool _keyNoticesActive;

    /// <summary>The chosen BYOK transcription provider's id while its key does not work, else null.</summary>
    public string? TranscriptionProviderNeedingKey => _transcriptionKeyNotice.Shown;

    /// <summary>The chosen BYOK post-processing provider's id while its key does not work, else null.</summary>
    public string? PostProcessingProviderNeedingKey => _postProcessingKeyNotice.Shown;

    /// <summary>Completes when the reads started so far have been applied. For tests.</summary>
    internal Task KeyNoticeChecks => Task.WhenAll(_transcriptionKeyNotice.Check, _postProcessingKeyNotice.Check);

    /// <summary>
    /// The editor window has closed, by any path. <see cref="BeginEditorSession"/> starts the
    /// notices; a read still running is dropped when it lands.
    /// </summary>
    public void StopKeyNotices()
    {
        _keyNoticesActive = false;
        if (_environment is not null) _environment.InstalledModelsChanged -= OnInstalledModelsChanged;
        RefreshKeyNotices();
    }

    private void RefreshKeyNotices()
    {
        Refresh(_transcriptionKeyNotice, IsYourProviderSource, CloudProviders, _cloudProvider);
        Refresh(_postProcessingKeyNotice, IsPpYourProviderSource, PostProcessingProviders, _postProcessingProvider);
    }

    private void Refresh(KeyNotice notice, bool isYourProvider, IReadOnlyList<string> offered, string provider)
    {
        // An id the picker does not list (a macOS mode's "hyperwhisper") has no name to show and no
        // known key. A custom endpoint carries its own optional key in the editor itself.
        var id = _keyNoticesActive && _readiness is not null && isYourProvider
            ? offered.FirstOrDefault(item => string.Equals(item, provider, StringComparison.OrdinalIgnoreCase)
                && !item.StartsWith("custom", StringComparison.Ordinal))
            : null;
        if (notice.Provider == id) return;
        // One step for a read that lands now: without a UI thread it runs beside this one.
        lock (notice)
        {
            notice.Provider = id;
            notice.Generation++;
            // Hidden until the read says otherwise, so a provider that has a key never flashes it.
            Show(notice, null);
        }
        notice.Check = id is null ? Task.CompletedTask : CheckKeyAsync(notice, id);
    }

    private async Task CheckKeyAsync(KeyNotice notice, string provider)
    {
        var generation = notice.Generation;
        var readiness = _readiness!;
        ReadinessState state;
        try
        {
            // Off the UI thread: the store read is synchronous, and Secret Service can take seconds.
            state = await Task.Run(async () =>
                await readiness.KnownKeyStateAsync(UnifiedModelCatalog.CredentialAccountFor(provider)));
        }
        catch (Exception)
        {
            return; // A store that threw says nothing about the key.
        }
        lock (notice)
        {
            if (generation != notice.Generation) return; // The user has moved on, or the editor closed.
            if (state is ReadinessState.MissingCredential or ReadinessState.Unauthorized) Show(notice, provider);
        }
    }

    private void Show(KeyNotice notice, string? provider)
    {
        if (notice.Shown == provider) return;
        notice.Shown = provider;
        Notify(notice.PropertyName);
    }

    private sealed class KeyNotice(string propertyName)
    {
        public string PropertyName { get; } = propertyName;
        /// <summary>The provider the last check was started for.</summary>
        public string? Provider { get; set; }
        /// <summary>The provider the notice names, or null while it is hidden.</summary>
        public string? Shown { get; set; }
        public int Generation { get; set; }
        public Task Check { get; set; } = Task.CompletedTask;
    }
}
