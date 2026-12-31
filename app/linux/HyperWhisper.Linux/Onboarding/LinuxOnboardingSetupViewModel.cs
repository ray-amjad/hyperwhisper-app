using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using HyperWhisper.CloudAccount;
using HyperWhisper.ModelReadiness;
using HyperWhisper.PortableApplication.ViewModels;

namespace HyperWhisper.Linux;

/// <summary>One row of the model step.</summary>
internal sealed class LinuxOnboardingModelRow(LinuxOnboardingModel model, Func<string, string> text) : ViewModelBase
{
    private bool _isInstalled;

    public LinuxOnboardingModel Model { get; } = model;
    public string Name => Model.Name;
    public bool IsRecommended => Model.IsRecommended;
    public string Description => text(Model.DescriptionKey);
    /// <summary>The size in the megabytes the Model Library prints.</summary>
    public string SizeText => $"{Model.SizeBytes / 1_000_000d:F0} MB";
    public bool IsInstalled { get => _isInstalled; internal set => Set(ref _isInstalled, value); }
    public override string ToString() => Name;
}

/// <summary>
/// The source step and the setup step behind it: HyperWhisper Cloud with an account key, a model on
/// this computer, or the user's own provider key. macOS spreads the second half over a configure and
/// a setup screen; here one screen carries both, with the same gate. Setup continues only with a
/// source that works, and "Skip setup" is always there.
/// </summary>
internal sealed class LinuxOnboardingSetupViewModel : ViewModelBase
{
    private readonly ILinuxOnboardingBackend _backend;
    private readonly Func<string, string> _text;
    private LinuxOnboardingSource? _source;
    private string _accountKey = string.Empty;
    private string? _cloudError;
    private bool _isActivating;
    private LinuxOnboardingModelRow? _selectedModel;
    private LinuxOnboardingModelRow? _downloading;
    private double _downloadProgress;
    private string? _downloadError;
    private LinuxOnboardingProvider? _selectedProvider;
    private string _providerKey = string.Empty;
    private string? _testedKey;
    private int _keyTest;
    private bool _isTestingKey;
    private string? _keyMessage;
    private bool _keyFailed;
    private bool _keySaved;

    public LinuxOnboardingSetupViewModel(ILinuxOnboardingBackend backend, Func<string, string> text)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _text = text ?? throw new ArgumentNullException(nameof(text));
        Models = new(backend.Models.Select(model => new LinuxOnboardingModelRow(model, text)));
        _selectedModel = Models.FirstOrDefault(row => row.IsRecommended) ?? Models.FirstOrDefault();
        backend.CloudChanged += (_, _) => NotifyCloud();
        ActivateCommand = new AsyncCommand(_ => ActivateAsync());
        GetCreditsCommand = new AsyncCommand(_ => { _backend.OpenGetCredits(); return Task.CompletedTask; });
        DownloadCommand = new AsyncCommand(_ => DownloadAsync());
        CancelDownloadCommand = new AsyncCommand(_ => { _backend.CancelDownload(); return Task.CompletedTask; });
        TestKeyCommand = new AsyncCommand(_ => TestKeyAsync());
        SaveKeyCommand = new AsyncCommand(_ => { SaveKey(); return Task.CompletedTask; });
        GetKeyCommand = new AsyncCommand(_ =>
        {
            if (SelectedProvider is { } provider) _backend.OpenGetKey(provider);
            return Task.CompletedTask;
        });
    }

    /// <summary>The choice, or whether it can be used, changed.</summary>
    public event EventHandler? Changed;

    // ---- source -------------------------------------------------------------------------------

    public LinuxOnboardingSource? Source
    {
        get => _source;
        set
        {
            if (!Set(ref _source, value)) return;
            Notify(nameof(IsCloud)); Notify(nameof(IsOnDevice)); Notify(nameof(IsOwnKey));
            Notify(nameof(Title)); Notify(nameof(Subtitle));
            if (value == LinuxOnboardingSource.OwnKey) SelectedProvider ??= Providers.FirstOrDefault();
            RaiseChanged();
        }
    }

    // Each card binds one of these two ways. The group unticks the old card, which writes false;
    // only a tick is a choice.
    public bool IsCloud { get => Source == LinuxOnboardingSource.Cloud; set { if (value) Source = LinuxOnboardingSource.Cloud; } }
    public bool IsOnDevice { get => Source == LinuxOnboardingSource.OnDevice; set { if (value) Source = LinuxOnboardingSource.OnDevice; } }
    public bool IsOwnKey { get => Source == LinuxOnboardingSource.OwnKey; set { if (value) Source = LinuxOnboardingSource.OwnKey; } }

    /// <summary>False when this install carries neither local engine, so the card is not offered.</summary>
    public bool HasOnDevice => Models.Count > 0;

    public string Title => _text(Source switch
    {
        LinuxOnboardingSource.Cloud => "onboarding.configure.cloud.title",
        LinuxOnboardingSource.OnDevice => "onboarding.configure.onDevice.title",
        LinuxOnboardingSource.OwnKey => "onboarding.configure.provider.title",
        _ => "onboarding.configure.noSource.title",
    });

    public string Subtitle => _text(Source switch
    {
        LinuxOnboardingSource.Cloud => "onboarding.configure.cloud.subtitle",
        LinuxOnboardingSource.OnDevice => "onboarding.configure.onDevice.subtitle",
        LinuxOnboardingSource.OwnKey => "onboarding.source.provider.description",
        _ => "onboarding.configure.noSource.caption",
    });

    /// <summary>The chosen source works now, so setup may go on.</summary>
    public bool IsReady => Source switch
    {
        LinuxOnboardingSource.Cloud => IsCloudActive,
        LinuxOnboardingSource.OnDevice => SelectedModel is { IsInstalled: true },
        LinuxOnboardingSource.OwnKey => SelectedProvider is not null && IsKeySaved,
        _ => false,
    };

    public LinuxOnboardingChoice? Choice => !IsReady ? null : Source switch
    {
        LinuxOnboardingSource.Cloud => new(LinuxOnboardingSource.Cloud),
        LinuxOnboardingSource.OnDevice => new(LinuxOnboardingSource.OnDevice, Model: SelectedModel!.Model),
        _ => new(LinuxOnboardingSource.OwnKey, Provider: SelectedProvider),
    };

    // ---- HyperWhisper Cloud -------------------------------------------------------------------

    public string AccountKey
    {
        get => _accountKey;
        set
        {
            if (!Set(ref _accountKey, value ?? string.Empty)) return;
            CloudError = null;
            Notify(nameof(ShowsAccountKeyFormatHint));
            Notify(nameof(CanActivate));
        }
    }

    public bool ShowsAccountKeyFormatHint => AccountKeyFormat.ShowsHint(AccountKey);
    public bool IsCloudActive => _backend.IsCloudActive;
    public bool IsActivating
    {
        get => _isActivating;
        private set { if (Set(ref _isActivating, value)) { Notify(nameof(CanActivate)); Notify(nameof(ActivateLabel)); } }
    }
    public bool CanActivate => !IsActivating && AccountKeyFormat.IsPlausible(AccountKey);
    public string ActivateLabel => _text(IsActivating
        ? "onboarding.setup.cloud.activating" : "onboarding.setup.cloud.activate");
    public string? CloudError { get => _cloudError; private set { if (Set(ref _cloudError, value)) Notify(nameof(HasCloudError)); } }
    public bool HasCloudError => CloudError is not null;
    public string? CloudCreditsText => IsCloudActive && _backend.CloudCredits is { Length: > 0 } credits
        ? $"{credits} {_text("onboarding.configure.cloud.creditsCaption")}" : null;
    public ICommand ActivateCommand { get; }
    public ICommand GetCreditsCommand { get; }

    public async Task ActivateAsync()
    {
        if (!CanActivate) return;
        IsActivating = true;
        CloudError = null;
        try
        {
            var error = await _backend.ActivateCloudAsync(AccountKeyFormat.Normalize(AccountKey));
            // The key is in secure storage now and is never shown again.
            if (error is null) AccountKey = string.Empty;
            else CloudError = Format("onboarding.setup.cloud.error", error);
        }
        finally
        {
            IsActivating = false;
            NotifyCloud();
        }
    }

    // ---- on this computer ---------------------------------------------------------------------

    public ObservableCollection<LinuxOnboardingModelRow> Models { get; }

    public LinuxOnboardingModelRow? SelectedModel
    {
        get => _selectedModel;
        set
        {
            // The list writes null while it is rebuilt or hidden; that is not a choice.
            if (value is null || !Set(ref _selectedModel, value)) return;
            DownloadError = null;
            NotifyModel();
        }
    }

    public bool IsDownloading => _downloading is not null;
    /// <summary>The model is chosen, is not here yet, and nothing else is on its way.</summary>
    public bool CanDownload => !IsDownloading && SelectedModel is { IsInstalled: false };
    public bool IsSelectedModelInstalled => SelectedModel is { IsInstalled: true };
    public string DownloadLabel => Format("onboarding.setup.onDevice.download", SelectedModel?.Name ?? string.Empty);
    public double DownloadPercent => Math.Floor(_downloadProgress * 100);
    public string DownloadText =>
        Format("onboarding.setup.onDevice.downloading", DownloadPercent.ToString("F0", CultureInfo.CurrentCulture));
    public string? DownloadError { get => _downloadError; private set { if (Set(ref _downloadError, value)) Notify(nameof(HasDownloadError)); } }
    public bool HasDownloadError => DownloadError is not null;
    public ICommand DownloadCommand { get; }
    public ICommand CancelDownloadCommand { get; }

    /// <summary>Asks which offered models are already here. The first installed one becomes the pick, so
    /// a user who already has a model is not asked to download another.</summary>
    public async Task RefreshInstalledModelsAsync()
    {
        foreach (var row in Models) row.IsInstalled = await _backend.IsModelInstalledAsync(row.Model);
        if (SelectedModel is not { IsInstalled: true } && !IsDownloading
            && Models.FirstOrDefault(row => row.IsInstalled) is { } installed)
            SelectedModel = installed;
        NotifyModel();
    }

    public async Task DownloadAsync()
    {
        if (!CanDownload || SelectedModel is not { } row) return;
        _downloading = row;
        DownloadError = null;
        ReportProgress(0);
        NotifyModel();
        string? error;
        try
        {
            // A progress step that lands after the end must not move the next download's bar.
            error = await _backend.DownloadModelAsync(row.Model,
                value => { if (ReferenceEquals(_downloading, row)) ReportProgress(value); });
            row.IsInstalled = error is null;
        }
        finally { _downloading = null; }
        if (error is { Length: > 0 }) DownloadError = Format("onboarding.setup.onDevice.error", error);
        NotifyModel();
    }

    private void ReportProgress(double value)
    {
        _downloadProgress = Math.Clamp(value, 0, 1);
        Notify(nameof(DownloadPercent)); Notify(nameof(DownloadText));
    }

    // ---- the user's own key -------------------------------------------------------------------

    public IReadOnlyList<LinuxOnboardingProvider> Providers => _backend.Providers;

    public LinuxOnboardingProvider? SelectedProvider
    {
        get => _selectedProvider;
        set
        {
            if (value is null || !Set(ref _selectedProvider, value)) return;
            // A key typed for one company must never be sent to, or saved under, another.
            _providerKey = string.Empty;
            Notify(nameof(ProviderKey));
            ForgetKeyTest();
            IsKeySaved = _backend.HasSavedKey(value);
            if (IsKeySaved) ShowKeyMessage("onboarding.setup.provider.saved", failed: false);
            Notify(nameof(HasProvider));
            NotifyKey();
        }
    }

    public bool HasProvider => SelectedProvider is not null;

    public string ProviderKey
    {
        get => _providerKey;
        set
        {
            if (!Set(ref _providerKey, value ?? string.Empty)) return;
            ForgetKeyTest();
            NotifyKey();
        }
    }

    public bool IsTestingKey { get => _isTestingKey; private set => Set(ref _isTestingKey, value); }
    public bool CanTestKey => HasProvider && !IsTestingKey && !string.IsNullOrWhiteSpace(ProviderKey);
    /// <summary>Only the key that was tested may be saved.</summary>
    public bool CanSaveKey => !IsTestingKey && _testedKey is not null && _testedKey == ProviderKey.Trim();
    public bool IsKeySaved { get => _keySaved; private set => Set(ref _keySaved, value); }
    public string TestKeyLabel => _text(IsTestingKey
        ? "onboarding.configure.test.testing" : "onboarding.configure.provider.testKey");
    public string? KeyMessage { get => _keyMessage; private set { if (Set(ref _keyMessage, value)) Notify(nameof(HasKeyMessage)); } }
    public bool HasKeyMessage => KeyMessage is not null;
    public bool IsKeyFailure { get => _keyFailed; private set => Set(ref _keyFailed, value); }
    public ICommand TestKeyCommand { get; }
    public ICommand SaveKeyCommand { get; }
    public ICommand GetKeyCommand { get; }

    public async Task TestKeyAsync()
    {
        if (!CanTestKey || SelectedProvider is not { } provider) return;
        var key = ProviderKey.Trim();
        var test = ++_keyTest;
        IsTestingKey = true;
        KeyMessage = null;
        NotifyKey();
        ProviderHealthOutcome outcome;
        try { outcome = await _backend.TestKeyAsync(provider, key); }
        catch (Exception) { outcome = ProviderHealthOutcome.Unreachable; }
        // The company or the key changed while the answer was on its way: it is about neither.
        if (test != _keyTest) return;
        IsTestingKey = false;
        if (outcome == ProviderHealthOutcome.Unsupported)
        {
            // Meta offers no way to check a key without transcribing. As on macOS and Windows the key
            // is stored and the first dictation checks it, and the line says so.
            _testedKey = key;
            SaveKey("onboarding.configure.test.unverified");
            return;
        }
        if (outcome == ProviderHealthOutcome.Healthy) _testedKey = key;
        ShowKeyMessage(outcome switch
        {
            ProviderHealthOutcome.Healthy => "onboarding.configure.test.healthy",
            ProviderHealthOutcome.Unauthorized => "onboarding.configure.test.unauthorized",
            _ => "onboarding.configure.test.unreachable",
        }, failed: outcome != ProviderHealthOutcome.Healthy);
        NotifyKey();
    }

    public void SaveKey() => SaveKey("onboarding.setup.provider.saved");

    private void SaveKey(string savedMessage)
    {
        if (!CanSaveKey || SelectedProvider is not { } provider) return;
        if (_backend.SaveKey(provider, ProviderKey.Trim()) is { } error)
        {
            KeyMessage = Format("onboarding.setup.provider.error", error);
            IsKeyFailure = true;
            NotifyKey();
            return;
        }
        // Stored securely now, and never shown again.
        ProviderKey = string.Empty;
        IsKeySaved = true;
        ShowKeyMessage(savedMessage, failed: false);
        NotifyKey();
    }

    private void ForgetKeyTest()
    {
        _keyTest++;
        _testedKey = null;
        IsTestingKey = false;
        KeyMessage = null;
        IsKeyFailure = false;
    }

    private void ShowKeyMessage(string key, bool failed)
    {
        KeyMessage = _text(key);
        IsKeyFailure = failed;
    }

    // -------------------------------------------------------------------------------------------

    private string Format(string key, string value) =>
        string.Format(CultureInfo.CurrentCulture, _text(key), value);

    private void NotifyCloud()
    {
        Notify(nameof(IsCloudActive)); Notify(nameof(CloudCreditsText));
        RaiseChanged();
    }

    private void NotifyModel()
    {
        Notify(nameof(IsDownloading)); Notify(nameof(CanDownload)); Notify(nameof(IsSelectedModelInstalled));
        Notify(nameof(DownloadLabel));
        RaiseChanged();
    }

    private void NotifyKey()
    {
        Notify(nameof(CanTestKey)); Notify(nameof(CanSaveKey)); Notify(nameof(TestKeyLabel));
        RaiseChanged();
    }

    private void RaiseChanged()
    {
        Notify(nameof(IsReady));
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
