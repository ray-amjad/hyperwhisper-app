// LICENSE MANAGER
// Coordinates HyperWhisper Cloud license operations and UI state. The license key
// is the Cloud "wallet" (status drives the Cloud transcription identifier). Local
// transcription/model downloads are free & unlimited (open source) — no trial gate.
//
// COMPONENTS:
// - LicenseNetworkService: API calls and local caching
// - DeviceIdService: Device identification
//
// USAGE:
// - Singleton accessible via LicenseManager.Instance
// - SettingsPage for license UI
// - HyperWhisperCloudService for transcription identifiers
//
// EVENTS:
// - LicenseStatusChanged: Fired when license status changes
// - PropertyChanged: Fired when any property changes
//
// METHODS:
// - ActivateLicenseAsync(): Validates and stores a license key
// - DeactivateLicense(): Clears stored license (returns to trial)
// - LoadStoredLicenseAsync(): Loads and validates stored license on startup

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HyperWhisper.Data.Entities;
using HyperWhisper.Localization;
using HyperWhisper.Models;
using AccountKeyFormat = HyperWhisper.CloudAccount.AccountKeyFormat;

namespace HyperWhisper.Services;

/// <summary>
/// Orchestrates license operations and maintains application state.
/// </summary>
public sealed class LicenseManager : INotifyPropertyChanged
{
    // =========================================================================
    // CONSTANTS
    // =========================================================================

    /// <summary>
    /// URL for purchase page. `/credits` is the universal "go Cloud" path — a guest
    /// buy mints and emails an account key; the retired `/checkout` product is gone.
    /// </summary>
    private const string PurchaseUrl = "https://www.hyperwhisper.com/credits";

    /// <summary>
    /// URL for user portal (manage billing, credits).
    /// </summary>
    private const string UserPortalUrl = "https://www.hyperwhisper.com/user";

    // =========================================================================
    // SINGLETON INSTANCE
    // =========================================================================

    private static LicenseManager? _instance;
    private static readonly object _lock = new();

    /// <summary>
    /// Gets the singleton instance of LicenseManager.
    /// </summary>
    public static LicenseManager Instance
    {
        get
        {
            if (_instance == null)
            {
                lock (_lock)
                {
                    _instance ??= new LicenseManager();
                }
            }
            return _instance;
        }
    }

    // =========================================================================
    // STATE
    // =========================================================================

    private LicenseStatus _licenseStatus = LicenseStatus.Trial;
    private bool _isValidating;
    private bool _isDeactivating;
    private string? _lastError;
    private string? _customerEmail;

    // =========================================================================
    // EVENTS
    // =========================================================================

    /// <summary>
    /// Fired when any property changes (for UI binding).
    /// </summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// Fired when license status changes.
    /// </summary>
    public event EventHandler? LicenseStatusChanged;

    // =========================================================================
    // CONSTRUCTOR
    // =========================================================================

    private LicenseManager()
    {
        LoggingService.Info("LicenseManager: Initialized");
    }

    // =========================================================================
    // PUBLIC PROPERTIES
    // =========================================================================

    /// <summary>
    /// Current license status.
    /// </summary>
    public LicenseStatus LicenseStatus
    {
        get => _licenseStatus;
        private set
        {
            if (_licenseStatus != value)
            {
                _licenseStatus = value;
                OnPropertyChanged();
                LicenseStatusChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <summary>
    /// Whether license validation is in progress.
    /// </summary>
    public bool IsValidating
    {
        get => _isValidating;
        private set
        {
            if (_isValidating != value)
            {
                _isValidating = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>
    /// Whether deactivation is in progress.
    /// </summary>
    public bool IsDeactivating
    {
        get => _isDeactivating;
        private set
        {
            if (_isDeactivating != value)
            {
                _isDeactivating = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>
    /// Error message from last validation attempt.
    /// </summary>
    public string? LastError
    {
        get => _lastError;
        private set
        {
            if (_lastError != value)
            {
                _lastError = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>
    /// Customer email associated with the license.
    /// </summary>
    public string? CustomerEmail
    {
        get => _customerEmail;
        private set
        {
            if (_customerEmail != value)
            {
                _customerEmail = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>
    /// Whether the user has an active Cloud license.
    /// </summary>
    public bool IsLicensed => _licenseStatus == LicenseStatus.Active;

    // =========================================================================
    // LICENSE OPERATIONS
    // =========================================================================

    /// <summary>
    /// Activates a license key by validating it with the server.
    /// </summary>
    /// <param name="licenseKey">The license key to activate.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Validation result with status and error info.</returns>
    public async Task<LicenseValidationResult> ActivateLicenseAsync(
        string licenseKey,
        CancellationToken cancellationToken = default)
    {
        // #1489: text that cannot be any key (empty, over 64 characters, whitespace inside,
        // non-ASCII) is refused here, before the network, and the licence state is left
        // alone. The fields already keep Activate off for it; this covers every other caller.
        if (!AccountKeyFormat.IsPlausible(licenseKey))
        {
            LoggingService.Info("LicenseManager: refused text that cannot be an account key; nothing was sent");
            return LicenseValidationResult.Failed(Loc.S("license.error.keyFormat"));
        }

        return await ValidateAndApplyAsync(AccountKeyFormat.Normalize(licenseKey), cancellationToken);
    }

    /// <summary>
    /// Validates a key with the server and applies the verdict. The stored-key revalidation
    /// in <see cref="LoadStoredLicenseAsync"/> comes straight here: a key already on file is
    /// the server's to judge, not the entry-field format check's.
    /// </summary>
    private async Task<LicenseValidationResult> ValidateAndApplyAsync(
        string licenseKey,
        CancellationToken cancellationToken)
    {
        IsValidating = true;
        LastError = null;

        try
        {
            LoggingService.Info("LicenseManager: Activating license...");

            var result = await LicenseNetworkService.Instance.ValidateLicenseAsync(licenseKey, cancellationToken);

            // A CANCELLED activation is not a verdict about the licence.
            //
            // LicenseNetworkService swallows OperationCanceledException and answers
            // Failed(..., LicenseStatus.Invalid), and ProcessValidationResult writes
            // whatever it is handed straight into the process-wide LicenseStatus. So
            // a licensed user who pressed Activate in first run and then clicked
            // Back, or Set Up Later, before the response landed had IsLicensed go
            // false for the rest of the session: the sidebar flipped to the
            // unlicensed layout and Credits went null, over a licence that is
            // perfectly valid. Onboarding is the first caller that hands this method
            // a token the UI routinely cancels; the settings page passes
            // CancellationToken.None, which is why this could not happen before.
            //
            // A VALID result is still processed. If the activation reached the server
            // before the cancel, recording it is strictly better than dropping it.
            if (cancellationToken.IsCancellationRequested && !result.IsValid)
            {
                LoggingService.Info(
                    "LicenseManager: activation was cancelled; leaving the stored licence state untouched");
                return result;
            }

            ProcessValidationResult(result);

            return result;
        }
        finally
        {
            IsValidating = false;
        }
    }

    /// <summary>
    /// Checks a license key WITHOUT activating it. Read only: it does not call
    /// ProcessValidationResult, so LicenseStatus, CustomerEmail and LastError are
    /// untouched, and the network service's probe path does not store the key or
    /// write the validation cache either.
    ///
    /// This preserves the macOS invariant (LicenseManager.probeLicense) that the
    /// onboarding "Test access key" button is a lookup and "Activate" is the one
    /// explicit account action. Collapsing Test into ActivateLicenseAsync would
    /// quietly change what pressing a button does.
    /// </summary>
    public Task<LicenseValidationResult> ProbeLicenseAsync(
        string licenseKey,
        CancellationToken cancellationToken = default)
    {
        // #1489: the probe sends the key too, so it gets the same refusal as activation.
        if (!AccountKeyFormat.IsPlausible(licenseKey))
            return Task.FromResult(LicenseValidationResult.Failed(Loc.S("license.error.keyFormat")));

        return LicenseNetworkService.Instance.ProbeLicenseAsync(
            AccountKeyFormat.Normalize(licenseKey), cancellationToken);
    }

    /// <summary>
    /// Deactivates the license locally (clears stored data).
    /// </summary>
    /// <returns>True if deactivation succeeded.</returns>
    public bool DeactivateLicense()
    {
        IsDeactivating = true;
        LastError = null;

        try
        {
            LoggingService.Info("LicenseManager: Deactivating license...");

            // Clear stored license data
            LicenseNetworkService.Instance.ClearStoredLicense();

            // Reset state
            LicenseStatus = LicenseStatus.Trial;
            CustomerEmail = null;

            LoggingService.Info("LicenseManager: License deactivated, reverted to trial");
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            LoggingService.Error($"LicenseManager: Deactivation failed: {ex.Message}");
            return false;
        }
        finally
        {
            IsDeactivating = false;
        }
    }

    /// <summary>
    /// Loads stored license from cache, revalidates if cache expired (24h).
    /// Also loads remote trial config.
    /// Call this on app startup.
    /// </summary>
    public async Task LoadStoredLicenseAsync(CancellationToken cancellationToken = default)
    {
        LoggingService.Info("LicenseManager: Loading stored license...");

        var storedKey = LicenseNetworkService.Instance.GetStoredLicenseKey();

        if (string.IsNullOrEmpty(storedKey))
        {
            LoggingService.Info("LicenseManager: No stored license, using trial mode");
            LicenseStatus = LicenseStatus.Trial;
        }
        else if (LicenseNetworkService.Instance.ShouldRevalidate())
        {
            // Check if we should revalidate (cache older than 24h)
            LoggingService.Info("LicenseManager: Cache expired, revalidating license...");
            await ValidateAndApplyAsync(storedKey, cancellationToken);
        }
        else
        {
            // Use cached status
            var cachedStatus = LicenseNetworkService.Instance.GetCachedStatus();
            if (cachedStatus.HasValue)
            {
                LoggingService.Info($"LicenseManager: Using cached license status: {cachedStatus.Value}");
                LicenseStatus = cachedStatus.Value;
            }
            else
            {
                // Revalidate if no valid cache
                await ValidateAndApplyAsync(storedKey, cancellationToken);
            }
        }

        // No remote trial-config fetch — local limits are removed (open source).
    }

    /// <summary>
    /// Gets the stored license key if available.
    /// </summary>
    public string? GetStoredLicenseKey()
    {
        return LicenseNetworkService.Instance.GetStoredLicenseKey();
    }

    /// <summary>
    /// True when the Cloud page should explain a licence that STOPPED working —
    /// the "expired or no longer valid" banner above the activation card.
    /// </summary>
    /// <remarks>
    /// It is a claim about a licence this device once had, and it needs one, so
    /// it also needs a stored key. A key is only ever stored after it validates
    /// (<c>LicenseNetworkService</c> persists on success alone), so no stored key
    /// means no licence has ever worked here.
    ///
    /// Without that second half, the first wrong key a fresh install ever typed
    /// produced <see cref="LicenseStatus.Invalid"/> and was told "Your license
    /// key is no longer valid" — expired or revoked — about an account that has
    /// never existed, pointing at billing instead of at the typo (#511). The
    /// activation card's own inline error already says what really happened:
    /// "License key not found".
    /// </remarks>
    public static bool ShouldExplainLapsedLicense(LicenseStatus status, bool hasStoredKey)
        => hasStoredKey && status is LicenseStatus.Expired or LicenseStatus.Invalid;

    // =========================================================================
    // HYPERWHISPER CLOUD
    // =========================================================================

    /// <summary>
    /// Returns license key if active, otherwise device ID for credit tracking.
    /// Used by HyperWhisperCloudService for authentication.
    /// </summary>
    /// <returns>Tuple of (identifier, isLicensed).</returns>
    public (string Identifier, bool IsLicensed) GetTranscriptionIdentifier()
    {
        if (_licenseStatus == LicenseStatus.Active)
        {
            var key = LicenseNetworkService.Instance.GetStoredLicenseKey();
            if (!string.IsNullOrEmpty(key))
            {
                return (key, true);
            }
        }

        return (DeviceIdService.Instance.GetDeviceId(), false);
    }

    /// <summary>
    /// The credits purchase URL — the same `/credits` destination as
    /// <see cref="OpenPurchasePage()"/>, for the right wallet: a guest's URL has the
    /// device ID, a licensed user's URL has the account's reference, which is asked
    /// for first. Single source of truth for the credits URL. macOS counterpart:
    /// <c>CreditsPage</c> in LicenseManager.swift.
    /// </summary>
    public Task<string> GetCreditsPurchaseUrlAsync()
    {
        var (identifier, isLicensed) = GetTranscriptionIdentifier();
        return CreditsPurchaseUrlAsync(identifier, isLicensed, LicenseNetworkService.Instance);
    }

    internal static async Task<string> CreditsPurchaseUrlAsync(
        string identifier, bool isLicensed, LicenseNetworkService network)
        => isLicensed
            ? BuildAccountCreditsUrl(await network.GetAccountReferenceAsync(identifier).ConfigureAwait(false))
            : $"{PurchaseUrl}?device_id={Uri.EscapeDataString(identifier)}";

    /// <summary>
    /// The credits page for a licensed user. Anything but a UUID, such as the null of
    /// a failed request, opens it for an unknown account and the website asks.
    /// </summary>
    internal static string BuildAccountCreditsUrl(string? reference)
    {
        var account = reference is not null && AccountReferencePattern.IsMatch(reference) ? reference : "unknown";
        return $"{PurchaseUrl}?account={account}";
    }

    private static readonly Regex AccountReferencePattern = new(
        @"\A[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // =========================================================================
    // EXTERNAL LINKS
    // =========================================================================

    /// <summary>
    /// Opens the purchase page in the default browser.
    /// </summary>
    public void OpenPurchasePage()
        => OpenPurchasePage(out _);

    public bool OpenPurchasePage(out string? errorMessage)
        => TryOpenExternalUrl(PurchaseUrl, "purchase page", out errorMessage);

    /// <summary>
    /// Opens the user portal in the default browser.
    /// </summary>
    public void OpenUserPortal()
        => OpenUserPortal(out _);

    public bool OpenUserPortal(out string? errorMessage)
        => TryOpenExternalUrl(UserPortalUrl, "user portal", out errorMessage);

    private static bool TryOpenExternalUrl(string url, string label, out string? errorMessage)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
            errorMessage = null;
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            LoggingService.Error($"LicenseManager: Failed to open {label}: {ex.Message}");
            return false;
        }
    }

    // =========================================================================
    // PRIVATE METHODS
    // =========================================================================

    /// <summary>
    /// Processes a validation result and updates state.
    /// </summary>
    private void ProcessValidationResult(LicenseValidationResult result)
    {
        LicenseStatus = result.Status;
        CustomerEmail = result.CustomerEmail;

        if (!result.IsValid)
        {
            LastError = result.ErrorMessage;
        }
        else
        {
            LastError = null;
        }

        LoggingService.Info($"LicenseManager: License status updated to {result.Status}");
    }

    /// <summary>
    /// Raises the PropertyChanged event.
    /// </summary>
    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
