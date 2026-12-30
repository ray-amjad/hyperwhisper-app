// HYPERWHISPER CLOUD MANAGER
// Manages HyperWhisper Cloud credit balance fetching and caching.
//
// RESPONSIBILITIES:
// 1. Fetch credit balance from /usage endpoint
// 2. Cache balance for 60 seconds to reduce API calls
// 3. Invalidate cache on license status changes
// 4. Provide UI-bindable properties for credit display
//
// CACHING STRATEGY:
// - 60-second cache duration (matches macOS)
// - Cache invalidated on license status change (device ID ↔ license key)
// - Force refresh available for user-initiated refresh
//
// API ENDPOINT: GET /usage, with the account key in `Authorization: Bearer`,
// or with ?identifier=<device_id> when there is no key
//
// THREAD SAFETY:
// - Singleton instance with lock-based thread safety
// - All state mutations on main/UI thread via INotifyPropertyChanged
//
// USAGE:
//   var manager = HyperWhisperCloudManager.Instance;
//   await manager.FetchCreditsAsync();
//   var balance = manager.Credits?.FormattedBalance;
//
// EVENTS:
// - PropertyChanged: Fired when any property changes (for UI binding)
// - CreditsUpdated: Fired after successful credit fetch

using System;
using System.ComponentModel;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HyperWhisper.CloudAccount;
using HyperWhisper.Configuration;
using HyperWhisper.Data.Entities;
using HyperWhisper.Models;

namespace HyperWhisper.Services;

/// <summary>
/// Manages HyperWhisper Cloud credit balance with caching and license awareness.
/// </summary>
public sealed class HyperWhisperCloudManager : INotifyPropertyChanged, IDisposable
{
    // =========================================================================
    // CONSTANTS
    // =========================================================================

    /// <summary>
    /// Cache duration in seconds (60 seconds, matching macOS).
    /// </summary>
    private const int CacheDurationSeconds = 60;

    /// <summary>
    /// Request timeout in seconds.
    /// </summary>
    private const int RequestTimeoutSeconds = 10;

    // =========================================================================
    // SINGLETON INSTANCE
    // =========================================================================

    private static HyperWhisperCloudManager? _instance;
    private static readonly object _lock = new();

    /// <summary>
    /// Gets the singleton instance of HyperWhisperCloudManager.
    /// </summary>
    public static HyperWhisperCloudManager Instance
    {
        get
        {
            if (_instance == null)
            {
                lock (_lock)
                {
                    _instance ??= new HyperWhisperCloudManager();
                }
            }
            return _instance;
        }
    }

    // =========================================================================
    // STATE
    // =========================================================================

    private readonly HttpClient _httpClient;
    private readonly Func<DateTime> _now;
    private readonly bool _subscribedToLicense;
    private HyperWhisperCloudCredits? _credits;
    private bool _isFetchingCredits;
    private string? _lastError;
    private DateTime? _lastFetchTime;
    private bool _disposed;

    // =========================================================================
    // EVENTS
    // =========================================================================

    /// <summary>
    /// Fired when any property changes (for UI binding).
    /// </summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// Fired after successful credit fetch.
    /// </summary>
    public event EventHandler? CreditsUpdated;

    // =========================================================================
    // CONSTRUCTOR
    // =========================================================================

    private HyperWhisperCloudManager()
        : this(new HttpClient { Timeout = TimeSpan.FromSeconds(RequestTimeoutSeconds) }, () => DateTime.UtcNow)
    {
        // Subscribe to license status changes to invalidate cache
        // When user switches between license key and device ID, we need fresh data
        LicenseManager.Instance.LicenseStatusChanged += OnLicenseStatusChanged;
        _subscribedToLicense = true;

        LoggingService.Info("HyperWhisperCloudManager: Initialized");
    }

    /// <summary>
    /// Test seam: builds a NON-singleton instance with a scripted HTTP client and a clock the
    /// caller drives by hand, so tests can script /usage replies and cross the 60 s cache
    /// without waiting. It does NOT subscribe to the process-wide <see cref="LicenseManager"/>.
    /// Visible to HyperWhisper.SmokeTests via InternalsVisibleTo (see HyperWhisper.csproj).
    /// Production always goes through <see cref="Instance"/>.
    /// </summary>
    internal HyperWhisperCloudManager(HttpClient httpClient, Func<DateTime> now)
    {
        _httpClient = httpClient;
        _now = now;
    }

    // =========================================================================
    // PUBLIC PROPERTIES
    // =========================================================================

    /// <summary>
    /// Current credit balance and account status.
    /// Null if never fetched or after error.
    /// </summary>
    public HyperWhisperCloudCredits? Credits
    {
        get => _credits;
        private set
        {
            if (_credits != value)
            {
                _credits = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasCredits));
                OnPropertyChanged(nameof(FormattedBalance));
                OnPropertyChanged(nameof(IsExhausted));
                OnPropertyChanged(nameof(IsLow));
            }
        }
    }

    /// <summary>
    /// Whether credits have been fetched successfully.
    /// </summary>
    public bool HasCredits => _credits != null;

    /// <summary>
    /// Whether credit fetch is in progress.
    /// </summary>
    public bool IsFetchingCredits
    {
        get => _isFetchingCredits;
        private set
        {
            if (_isFetchingCredits != value)
            {
                _isFetchingCredits = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>
    /// Error message from last fetch attempt.
    /// Null if last fetch succeeded.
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
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    /// <summary>
    /// Whether there's an error from the last fetch.
    /// </summary>
    public bool HasError => !string.IsNullOrEmpty(_lastError);

    /// <summary>
    /// Formatted balance string for UI display.
    /// Returns empty string if not available.
    /// </summary>
    public string FormattedBalance => _credits?.FormattedBalance ?? "";

    /// <summary>
    /// Whether credits are exhausted.
    /// </summary>
    public bool IsExhausted => _credits?.IsExhausted ?? false;

    /// <summary>
    /// Whether credits are running low.
    /// </summary>
    public bool IsLow => _credits?.IsLow ?? false;

    // =========================================================================
    // PUBLIC METHODS
    // =========================================================================

    /// <summary>
    /// Fetches credit balance from the server.
    /// Uses cached value if available and not expired.
    /// </summary>
    /// <param name="forceRefresh">If true, bypasses cache and fetches fresh data.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Credit balance, or null on error.</returns>
    /// <param name="licenseKeyOverride">
    /// A key that has been verified this session but is NOT yet stored. Onboarding probes a key
    /// before it activates it, and until activation <see cref="LicenseManager.GetTranscriptionIdentifier"/>
    /// answers with the device id, so the balance for the key the user just typed could not be
    /// read at all and the panel stayed on its placeholder. Server-side entitlement is unchanged:
    /// this only chooses which identifier the usage endpoint is asked about.
    /// </param>
    public async Task<HyperWhisperCloudCredits?> FetchCreditsAsync(
        bool forceRefresh = false,
        CancellationToken cancellationToken = default,
        string? licenseKeyOverride = null)
    {
        // STEP 1: Check cache (unless force refresh requested)
        if (!forceRefresh && IsCacheValid())
        {
            LoggingService.Debug("HyperWhisperCloudManager: Using cached credits");
            return _credits;
        }

        // STEP 2: Prevent concurrent fetches
        if (_isFetchingCredits)
        {
            LoggingService.Debug("HyperWhisperCloudManager: Fetch already in progress, skipping");
            return _credits;
        }

        IsFetchingCredits = true;
        LastError = null;

        try
        {
            LoggingService.Info("HyperWhisperCloudManager: Fetching credits...");

            // STEP 3: Build the request with the identifier. The account key goes in the
            // Authorization header, never in the URL, which ends up in logs (#2012).
            var (identifier, isLicensed) = string.IsNullOrWhiteSpace(licenseKeyOverride)
                ? LicenseManager.Instance.GetTranscriptionIdentifier()
                : (licenseKeyOverride.Trim(), true);

            // Text that cannot be a key is not a legal header value either: it gets the
            // server's answer to an unknown key, without a request.
            if (isLicensed && !AccountKeyFormat.IsPlausible(identifier))
            {
                throw new HttpRequestException("Invalid license key");
            }

            var url = isLicensed
                ? NetworkConfig.UsageEndpoint
                : $"{NetworkConfig.UsageEndpoint}?identifier={Uri.EscapeDataString(identifier)}";

            // Add force_refresh parameter if requested (bypasses server-side cache)
            if (forceRefresh)
            {
                url += isLicensed ? "?force_refresh=true" : "&force_refresh=true";
            }

            LoggingService.Debug($"HyperWhisperCloudManager: URL: {MaskUrl(url)}");
            LoggingService.Debug($"HyperWhisperCloudManager: Using {(isLicensed ? "license key" : "device ID")}");

            // STEP 4: Send request
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("User-Agent", $"HyperWhisper-Windows/{ClientInfoHeaders.Version}");
            ClientInfoHeaders.Apply(request);
            if (isLicensed)
            {
                request.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", AccountKeyFormat.Normalize(identifier));
            }

            var response = await _httpClient.SendAsync(request, cancellationToken);

            // STEP 5: Handle errors
            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                var errorMessage = ParseErrorMessage(errorBody) ?? $"HTTP {(int)response.StatusCode}";
                throw new HttpRequestException(errorMessage);
            }

            // STEP 6: Parse response
            var responseJson = await response.Content.ReadAsStringAsync(cancellationToken);
            var credits = JsonSerializer.Deserialize<HyperWhisperCloudCredits>(responseJson);

            if (credits == null)
            {
                throw new JsonException("Failed to parse credits response");
            }

            // STEP 7: Update state
            Credits = credits;
            _lastFetchTime = _now();

            LoggingService.Info($"HyperWhisperCloudManager: Credits fetched - {credits.FormattedBalance}");
            LoggingService.Debug($"  Account type: {credits.AccountType}");
            LoggingService.Debug($"  Credits: {credits.CreditsRemaining:F1}");
            LoggingService.Debug($"  Minutes: ~{credits.MinutesRemaining}");

            CreditsUpdated?.Invoke(this, EventArgs.Empty);
            return credits;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LastError = "Request timed out";
            LoggingService.Warn("HyperWhisperCloudManager: Request timed out");
            return null;
        }
        catch (HttpRequestException ex)
        {
            LastError = ex.Message;
            LoggingService.Error($"HyperWhisperCloudManager: Network error: {ex.Message}");
            return null;
        }
        catch (JsonException ex)
        {
            LastError = "Invalid response from server";
            LoggingService.Error($"HyperWhisperCloudManager: Parse error: {ex.Message}");
            return null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            LoggingService.Error($"HyperWhisperCloudManager: Unexpected error: {ex.Message}");
            return null;
        }
        finally
        {
            IsFetchingCredits = false;
        }
    }

    /// <summary>
    /// Makes the Cloud service re-read its cached verdict for <paramref name="licenseKey"/>:
    /// this route overwrites the entry /transcribe and /post-process are judged by.
    /// Returns true only when the reply says the key is licensed; any other reply, a
    /// timeout or a network error is false. A caller's cancel throws.
    ///
    /// Not <see cref="FetchCreditsAsync"/>: that one answers with the old balance while
    /// another fetch runs, hides a cancel, and writes the state the credits panel shows.
    /// </summary>
    internal async Task<bool> RefreshServerLicenseCacheAsync(string licenseKey, CancellationToken cancellationToken)
    {
        // Text that cannot be a key is not a legal header value either.
        if (!AccountKeyFormat.IsPlausible(licenseKey))
        {
            LoggingService.Warn("HyperWhisperCloudManager: Licence cache refresh skipped, the stored text cannot be a key");
            return false;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{NetworkConfig.UsageEndpoint}?force_refresh=true");
            request.Headers.Add("User-Agent", $"HyperWhisper-Windows/{ClientInfoHeaders.Version}");
            ClientInfoHeaders.Apply(request);
            // In the header, never in the URL, which ends up in logs (#2012).
            request.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", AccountKeyFormat.Normalize(licenseKey));

            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                LoggingService.Warn($"HyperWhisperCloudManager: Licence cache refresh refused (HTTP {(int)response.StatusCode})");
                return false;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<HyperWhisperCloudCredits>(json)?.IsLicensed == true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            LoggingService.Warn($"HyperWhisperCloudManager: Licence cache refresh failed ({ex.GetType().Name})");
            return false;
        }
    }

    /// <summary>
    /// Refreshes credits, bypassing cache.
    /// Convenience method for UI refresh buttons.
    /// </summary>
    public async Task RefreshCreditsAsync(CancellationToken cancellationToken = default)
    {
        await FetchCreditsAsync(forceRefresh: true, cancellationToken);
    }

    /// <summary>
    /// Invalidates the cached credits.
    /// Call this after transcription to get fresh balance.
    /// </summary>
    public void InvalidateCache()
    {
        _lastFetchTime = null;
        LoggingService.Debug("HyperWhisperCloudManager: Cache invalidated");
    }

    /// <summary>
    /// Clears all cached data and resets state.
    /// </summary>
    public void Clear()
    {
        Credits = null;
        LastError = null;
        _lastFetchTime = null;
        LoggingService.Debug("HyperWhisperCloudManager: Cleared all data");
    }

    // =========================================================================
    // PRIVATE METHODS
    // =========================================================================

    /// <summary>
    /// Checks if cached credits are still valid.
    /// </summary>
    private bool IsCacheValid()
    {
        if (_credits == null || _lastFetchTime == null)
            return false;

        var elapsed = _now() - _lastFetchTime.Value;
        return elapsed.TotalSeconds < CacheDurationSeconds;
    }

    /// <summary>
    /// Handles license status changes by invalidating cache.
    /// When user activates/deactivates license, the identifier changes,
    /// so we need to fetch fresh credit data.
    /// </summary>
    private void OnLicenseStatusChanged(object? sender, EventArgs e)
    {
        LoggingService.Info("HyperWhisperCloudManager: License status changed, invalidating cache");
        InvalidateCache();
        Credits = null; // Clear displayed credits to avoid showing stale data
    }

    /// <summary>
    /// Parses error message from API error response.
    /// </summary>
    private static string? ParseErrorMessage(string responseBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.TryGetProperty("error", out var errorElement))
            {
                return errorElement.GetString();
            }
            if (doc.RootElement.TryGetProperty("message", out var msgElement))
            {
                return msgElement.GetString();
            }
        }
        catch
        {
            // Ignore parse errors
        }
        return null;
    }

    /// <summary>
    /// Masks the URL to hide the identifier for logging.
    /// </summary>
    private static string MaskUrl(string url)
    {
        return System.Text.RegularExpressions.Regex.Replace(
            url,
            @"identifier=[^&]+",
            "identifier=***");
    }

    /// <summary>
    /// Raises the PropertyChanged event.
    /// </summary>
    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    // =========================================================================
    // DISPOSAL
    // =========================================================================

    public void Dispose()
    {
        if (!_disposed)
        {
            if (_subscribedToLicense)
            {
                LicenseManager.Instance.LicenseStatusChanged -= OnLicenseStatusChanged;
            }
            _httpClient.Dispose();
            _disposed = true;
        }
        GC.SuppressFinalize(this);
    }
}
