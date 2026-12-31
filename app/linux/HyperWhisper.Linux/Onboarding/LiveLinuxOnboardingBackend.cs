using System.Security.Cryptography;
using System.Text;
using HyperWhisper.Data.Entities;
using HyperWhisper.ModelManagement;
using HyperWhisper.ModelReadiness;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.PortableApplication.ViewModels;

namespace HyperWhisper.Linux;

/// <summary>
/// The running app behind the source and setup steps. Every write goes through the same view model
/// or repository the pages use, so Modes, Models, Account and Home show it at once.
/// </summary>
internal sealed class LiveLinuxOnboardingBackend : ILinuxOnboardingBackend
{
    private const string CredentialResource = "HyperWhisper";

    // The macOS shortlist, in its order: four of the library's models, so a first choice stays small.
    private static readonly (string Id, string DescriptionKey, bool IsParakeet)[] Shortlist =
    [
        ("parakeet-v2", "onboarding.model.parakeetV2.subtitle", true),
        ("parakeet-v3", "onboarding.model.parakeetV3.subtitle", true),
        ("base", "onboarding.model.whisperBase.subtitle", false),
        ("large-v3-turbo", "onboarding.model.whisperTurbo.subtitle", false),
    ];

    private readonly ApplicationShellViewModel _shell;
    private readonly ModeRepository _modes;
    private readonly ICredentialStore _credentials;
    private readonly PortableModelManager _manager;
    private readonly LinuxOnboardingModeReadiness _readiness;
    private readonly IProviderHealthProbe _probe;
    private readonly Func<string, string> _text;
    private readonly Action<string> _openKeyPage;
    private readonly Action _rollBackFailed;
    private readonly AudioInputDevice? _previousDevice;
    private readonly bool _hadSavedDevice;
    private readonly Dictionary<string, byte[]?> _previousKeys = new(StringComparer.Ordinal);
    private Mode? _previousMode;
    private Guid? _previousSelection;

    public LiveLinuxOnboardingBackend(
        ApplicationShellViewModel shell,
        ModeRepository modes,
        ICredentialStore credentials,
        PortableModelManager manager,
        LinuxOnboardingModeReadiness readiness,
        IProviderHealthProbe probe,
        bool whisperAvailable,
        bool parakeetAvailable,
        Func<string, string> providerName,
        Func<string, string> text,
        Action<string> openKeyPage,
        Action rollBackFailed)
    {
        _shell = shell;
        _modes = modes;
        _credentials = credentials;
        _manager = manager;
        _readiness = readiness;
        _probe = probe;
        _text = text;
        _openKeyPage = openKeyPage;
        _rollBackFailed = rollBackFailed;
        _hadSavedDevice = shell.Microphone?.SavedDeviceName is not null;
        _previousDevice = shell.Recording?.SelectedAudioDevice;
        if (shell.Account is { } account) account.PropertyChanged += OnAccountChanged;
        Models = OfferedModels(whisperAvailable, parakeetAvailable);
        Providers = OfferedProviders(shell.Modes.CloudProviders, providerName);
    }

    public IReadOnlyList<LinuxOnboardingModel> Models { get; }
    public IReadOnlyList<LinuxOnboardingProvider> Providers { get; }

    /// <summary>Only models an engine in this install can run; the first one left is the recommended one.</summary>
    internal static IReadOnlyList<LinuxOnboardingModel> OfferedModels(bool whisperAvailable, bool parakeetAvailable) =>
        Shortlist.Where(item => item.IsParakeet ? parakeetAvailable : whisperAvailable)
            .Select((item, index) =>
            {
                var model = PortableModelCatalog.All.First(candidate => candidate.Id == item.Id);
                return new LinuxOnboardingModel(
                    model.Id, model.DisplayName, item.DescriptionKey, model.ApproximateSizeBytes, item.IsParakeet, index == 0);
            }).ToArray();

    /// <summary>Every company the mode editor offers whose own key can transcribe; HyperWhisper Cloud is
    /// its own card.</summary>
    internal static IReadOnlyList<LinuxOnboardingProvider> OfferedProviders(
        IEnumerable<string> modeProviders, Func<string, string> name) =>
        modeProviders
            .Where(id => id != "hyperwhisper" && CloudSttModelCatalog.ForProvider(CatalogId(id)).Count > 0)
            .Select(id => new LinuxOnboardingProvider(id, name(id)))
            .ToArray();

    // A mode stores "geminitranscribe"; the speech catalog spells the same vendor with a hyphen.
    private static string CatalogId(string provider) => provider == "geminitranscribe" ? "gemini-transcribe" : provider;

    // ---- HyperWhisper Cloud -------------------------------------------------------------------

    public event EventHandler? CloudChanged;

    public bool IsCloudActive => _shell.Account?.IsActiveAccount == true;
    public string? CloudCredits => _shell.Account?.Credits;

    // The stored key is checked at start and its balance arrives later, so both can land while setup is open.
    private void OnAccountChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CloudAccountViewModel.IsActiveAccount) or nameof(CloudAccountViewModel.Credits))
            CloudChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<string?> ActivateCloudAsync(string accountKey)
    {
        if (_shell.Account is not { } account) return _text("onboarding.setup.selectFirst");
        account.AccountKey = accountKey;
        await account.ActivateAsync();
        if (account.IsActiveAccount && account.ActivationError is null) return null;
        var error = account.ActivationError ?? account.Status.Message;
        // Setup keeps its own copy to correct. Left here, the Account page would open with it later.
        account.AccountKey = string.Empty;
        return error;
    }

    public void OpenGetCredits() => _shell.Account?.PurchaseCommand.Execute(null);

    // ---- models -------------------------------------------------------------------------------

    // Off the UI thread: the installed check can read a file that is over a gigabyte.
    public Task<bool> IsModelInstalledAsync(LinuxOnboardingModel model) =>
        Task.Run(() => _manager.IsInstalled(PortableModelCatalog.All.First(item => item.Id == model.Id)));

    public async Task<string?> DownloadModelAsync(LinuxOnboardingModel model, Action<double> progress)
    {
        var library = _shell.Models;
        var row = library?.Items.FirstOrDefault(item => item.IsLocal && item.ModelId == model.Id);
        if (library is null || row is null) return _text("onboarding.setup.model.notFound");
        // The library downloads its selected row; the Models page then shows the same download.
        library.Selected = row;
        void OnRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ManagedModelViewModel.Progress)) progress(row.Progress);
        }
        row.PropertyChanged += OnRowChanged;
        try { await library.DownloadAsync(); }
        finally { row.PropertyChanged -= OnRowChanged; }
        if (row.Installed) return null;
        // A bar left between 0 and 1 reads as a download that still runs.
        row.Progress = 0;
        return library.Status.ErrorCode == "models.cancelled" ? string.Empty : library.Status.Message;
    }

    public void CancelDownload()
    {
        if (_shell.Models?.CancelCommand is { } cancel && cancel.CanExecute(null)) cancel.Execute(null);
    }

    // ---- provider keys ------------------------------------------------------------------------

    public bool HasSavedKey(LinuxOnboardingProvider provider)
    {
        var read = _credentials.Read(CredentialResource, Account(provider));
        if (read.Value is not { } bytes) return false;
        var present = read.IsSuccess && bytes.Length > 0;
        CryptographicOperations.ZeroMemory(bytes);
        return present;
    }

    public async Task<ProviderHealthOutcome> TestKeyAsync(LinuxOnboardingProvider provider, string key)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var model = CloudSttModelCatalog.ForProvider(CatalogId(provider.Id))[0].Value;
        var answer = await _probe.CheckAsync(
            new(provider.Id, model, ModelSurface.BatchTranscription, new ProviderCredential(key)), timeout.Token);
        return answer.Outcome;
    }

    public string? SaveKey(LinuxOnboardingProvider provider, string key)
    {
        var account = Account(provider);
        if (!_previousKeys.ContainsKey(account))
        {
            var previous = _credentials.Read(CredentialResource, account);
            // Without the old key a skip could not put it back, so nothing is overwritten.
            if (previous.IsFailure) return previous.Error!.Message;
            _previousKeys[account] = previous.Value;
        }
        var bytes = Encoding.UTF8.GetBytes(key);
        try
        {
            var saved = _credentials.Write(CredentialResource, account, bytes);
            if (saved.IsFailure) return saved.Error!.Message;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        _shell.Credentials?.Refresh();
        return null;
    }

    public void OpenGetKey(LinuxOnboardingProvider provider) => _openKeyPage(Account(provider));

    private static string Account(LinuxOnboardingProvider provider) =>
        UnifiedModelCatalog.CredentialAccountFor(provider.Id)
        ?? throw new InvalidOperationException($"No credential account for {provider.Id}.");

    // ---- the default mode ---------------------------------------------------------------------

    public async Task<LinuxOnboardingApplyResult> ApplyAsync(LinuxOnboardingChoice choice)
    {
        try
        {
            if (_previousMode is null)
            {
                var all = await _modes.ListAsync();
                _previousMode = all.FirstOrDefault(mode => mode.IsDefault) ?? all.FirstOrDefault();
                _previousSelection = _shell.Modes.Selected?.Id;
            }
            if (_previousMode is null) return LinuxOnboardingApplyResult.SaveFailed;
            // Always from the mode as setup found it, so a first pick leaves nothing in a second one.
            var mode = Clone(_previousMode);
            ApplyChoice(mode, choice);
            // Off the UI thread, for the same large file as above.
            if (!await Task.Run(() => _readiness.IsReadyAsync(mode).AsTask())) return LinuxOnboardingApplyResult.NotReady;
            await _modes.UpdateSafelyAsync(mode);
            await SelectAsync(mode.Id);
            return LinuxOnboardingApplyResult.Applied;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return LinuxOnboardingApplyResult.SaveFailed;
        }
    }

    /// <summary>
    /// The choice as mode fields, the mapping macOS and Windows use. Cloud also turns on Cloud clean-up;
    /// the other two start with none, because clean-up would need a second key or model.
    /// </summary>
    internal static void ApplyChoice(Mode mode, LinuxOnboardingChoice choice)
    {
        mode.CloudTranscriptionModel = null;
        mode.PostProcessingMode = choice.Source == LinuxOnboardingSource.Cloud ? 1 : 0;
        mode.PostProcessingProvider = choice.Source == LinuxOnboardingSource.Cloud ? "hyperwhispercloud" : "none";
        if (choice.Source == LinuxOnboardingSource.OnDevice)
        {
            var model = choice.Model ?? throw new ArgumentException("A local choice needs a model.", nameof(choice));
            mode.ProviderType = "local";
            mode.LocalEngine = model.IsParakeet ? "parakeet" : "whisper";
            mode.Model = model.Id;
            if (model.IsParakeet) mode.LocalParakeetModel = model.Id;
            else mode.ModelType = model.Id;
            return;
        }
        mode.ProviderType = "cloud";
        mode.CloudProvider = choice.Source == LinuxOnboardingSource.Cloud
            ? "hyperwhisper"
            : choice.Provider?.Id ?? throw new ArgumentException("An own-key choice needs a company.", nameof(choice));
        if (choice.Source == LinuxOnboardingSource.Cloud) mode.CloudAccuracyTier = "elevenLabsScribeV2";
    }

    public async Task RollBackAsync()
    {
        var restored = true;
        try
        {
            if (_previousMode is { } mode)
            {
                await _modes.UpdateSafelyAsync(Clone(mode));
                await SelectAsync(_previousSelection ?? mode.Id);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { restored = false; }

        foreach (var (account, key) in _previousKeys)
        {
            var result = key is { Length: > 0 }
                ? _credentials.Write(CredentialResource, account, key)
                : _credentials.Delete(CredentialResource, account);
            if (result.IsFailure) restored = false;
            if (key is not null) CryptographicOperations.ZeroMemory(key);
        }
        if (_previousKeys.Count > 0) _shell.Credentials?.Refresh();
        _previousKeys.Clear();
        _previousMode = null;

        if (_shell.Microphone is { } microphone)
        {
            if (!_hadSavedDevice) microphone.ChooseSystemDefault();
            else if (_previousDevice is not null) microphone.ChooseDevice(_previousDevice);
        }
        if (!restored) _rollBackFailed();
    }

    private async Task SelectAsync(Guid id)
    {
        await _shell.ReloadModesAsync();
        if (_shell.Modes.Items.FirstOrDefault(item => item.Id == id) is { } mode) _shell.Modes.Selected = mode;
    }

    // The request's own snapshot copies every column, so there is no second list of them here.
    private static Mode Clone(Mode mode) =>
        new TranscriptionWorkflowRequest(SelectedMode: mode).Snapshot().SelectedMode!;
}
