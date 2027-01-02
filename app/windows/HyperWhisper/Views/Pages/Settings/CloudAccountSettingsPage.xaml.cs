// CLOUD ACCOUNT SETTINGS PAGE
// One combined "HyperWhisper Cloud" panel replacing the old split License + Credits
// sections. Your account key is your wallet — one key = one identity = one credit
// pool. Toggles between a licensed view (balance + account info + masked account key)
// and an unlicensed view (activation + Get Credits CTA). Local transcription is free
// & unlimited (open source) — no trial usage UI.

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using HyperWhisper.Localization;
using HyperWhisper.Services;

using LicenseManager = HyperWhisper.Services.LicenseManager;
using AccountKeyFormat = HyperWhisper.CloudAccount.AccountKeyFormat;
using LicenseStatus = HyperWhisper.Models.LicenseStatus;

namespace HyperWhisper.Views.Pages.Settings;

public partial class CloudAccountSettingsPage : Page
{
    // Segoe MDL2 Assets glyphs for the account-key row.
    private const string RevealGlyph = "\uE7B3"; // RedEye — click to reveal
    private const string HideGlyph = "\uED1A";   // Hide — click to mask
    private const string CopyGlyph = "\uE8C8";   // Copy
    private const string CheckGlyph = "\uE73E";  // CheckMark — brief copy confirmation

    private bool _keyRevealed;
    private bool _isOpeningCreditsPage;

    public CloudAccountSettingsPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        HyperWhisperCloudManager.Instance.PropertyChanged += OnCreditsPropertyChanged;
        LicenseManager.Instance.LicenseStatusChanged += OnLicenseStatusChanged;

        RefreshUI();

        if (LicenseManager.Instance.LicenseStatus == LicenseStatus.Active)
        {
            LoggingService.Debug("CloudAccountSettingsPage: Loaded (licensed), fetching credits...");
            await FetchAndDisplayCreditsAsync(forceRefresh: true);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        HyperWhisperCloudManager.Instance.PropertyChanged -= OnCreditsPropertyChanged;
        LicenseManager.Instance.LicenseStatusChanged -= OnLicenseStatusChanged;
    }

    // =========================================================================
    // VIEW TOGGLING
    // =========================================================================

    private void RefreshUI()
    {
        var status = LicenseManager.Instance.LicenseStatus;
        var isLicensed = status == LicenseStatus.Active;

        LicensedView.Visibility = isLicensed ? Visibility.Visible : Visibility.Collapsed;
        UnlicensedView.Visibility = isLicensed ? Visibility.Collapsed : Visibility.Visible;
        CreditsRefreshButton.Visibility = isLicensed ? Visibility.Visible : Visibility.Collapsed;

        LicenseErrorText.Visibility = Visibility.Collapsed;
        UpdateActivateState();

        // Expired/Invalid: keep the activation view but explain WHY the customer
        // landed here instead of showing a fresh-install screen. The activation
        // box below the banner stays usable (renewed key, different key).
        //
        // Only for a device that HAS a stored key. That is what "returning
        // customer" means here, and it is the half the branch was missing: a
        // fresh install whose first-ever key was mistyped came through as
        // Invalid and was told its licence was no longer valid (#511).
        if (LicenseManager.ShouldExplainLapsedLicense(
                status,
                !string.IsNullOrEmpty(LicenseManager.Instance.GetStoredLicenseKey())))
        {
            LicenseStatusBannerText.Text = Loc.S(status == LicenseStatus.Expired
                ? "license.status.expired.description"
                : "license.status.invalid.description");

            var email = LicenseManager.Instance.CustomerEmail;
            LicenseStatusBannerEmail.Text = email ?? string.Empty;
            LicenseStatusBannerEmail.Visibility = string.IsNullOrEmpty(email)
                ? Visibility.Collapsed
                : Visibility.Visible;

            LicenseStatusBanner.Visibility = Visibility.Visible;
        }
        else
        {
            LicenseStatusBanner.Visibility = Visibility.Collapsed;
        }

        if (isLicensed)
        {
            UpdateKeyRow();
        }

        LoggingService.Debug($"CloudAccountSettingsPage: UI refreshed (status: {status})");
    }

    // =========================================================================
    // EVENT HANDLERS
    // =========================================================================

    private void OnCreditsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        Dispatcher.Invoke(() =>
        {
            switch (e.PropertyName)
            {
                case nameof(HyperWhisperCloudManager.IsFetchingCredits):
                    UpdateCreditsLoadingState();
                    break;
                case nameof(HyperWhisperCloudManager.Credits):
                case nameof(HyperWhisperCloudManager.HasCredits):
                    UpdateCreditsDisplay();
                    break;
                case nameof(HyperWhisperCloudManager.LastError):
                case nameof(HyperWhisperCloudManager.HasError):
                    UpdateCreditsErrorState();
                    break;
            }
        });
    }

    private void OnLicenseStatusChanged(object? sender, EventArgs e)
    {
        // Marshal to UI thread — license status may change on a background thread
        // (activation / deactivation). Activating flips us to the licensed layout
        // and triggers a credits fetch.
        Dispatcher.Invoke(() =>
        {
            _keyRevealed = false;
            RefreshUI();

            if (LicenseManager.Instance.LicenseStatus == LicenseStatus.Active)
            {
                LoggingService.Debug("CloudAccountSettingsPage: License status changed, refreshing credits...");
                _ = FetchAndDisplayCreditsAsync(forceRefresh: true);
            }
        });
    }

    // =========================================================================
    // CREDITS FETCHING
    // =========================================================================

    private async Task FetchAndDisplayCreditsAsync(bool forceRefresh = false)
    {
        UpdateCreditsLoadingState();

        try
        {
            var credits = await HyperWhisperCloudManager.Instance.FetchCreditsAsync(forceRefresh);

            if (credits != null)
            {
                UpdateCreditsDisplay();
            }
            else
            {
                UpdateCreditsErrorState();
            }
        }
        catch (Exception ex)
        {
            LoggingService.Error($"CloudAccountSettingsPage: Failed to fetch credits: {ex.Message}");
            UpdateCreditsErrorState();
        }
    }

    // =========================================================================
    // CREDITS UI UPDATE METHODS
    // =========================================================================

    private void UpdateCreditsLoadingState()
    {
        var manager = HyperWhisperCloudManager.Instance;
        var isLoading = manager.IsFetchingCredits;
        var hasCredits = manager.HasCredits;

        CreditsLoadingPanel.Visibility = isLoading && !hasCredits ? Visibility.Visible : Visibility.Collapsed;
        CreditsRefreshButton.IsEnabled = !isLoading;
    }

    private void UpdateCreditsDisplay()
    {
        var manager = HyperWhisperCloudManager.Instance;
        var credits = manager.Credits;

        if (credits == null)
        {
            CreditsDisplayPanel.Visibility = Visibility.Collapsed;
            CreditsAccountCard.Visibility = Visibility.Collapsed;
            return;
        }

        CreditsDisplayPanel.Visibility = Visibility.Visible;
        CreditsAccountCard.Visibility = Visibility.Visible;
        CreditsErrorPanel.Visibility = Visibility.Collapsed;
        CreditsLoadingPanel.Visibility = Visibility.Collapsed;

        CreditsMinutesText.Text = $"~{credits.MinutesRemaining}";
        CreditsDollarsText.Text = $"(${credits.DollarBalance:F2})";

        if (credits.IsExhausted)
        {
            CreditsMinutesText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorForegroundBrush");
        }
        else if (credits.IsLow)
        {
            CreditsMinutesText.SetResourceReference(TextBlock.ForegroundProperty, "WarningForegroundBrush");
        }
        else
        {
            CreditsMinutesText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        }

        CreditsLowWarning.Visibility = credits.IsLow && !credits.IsExhausted ? Visibility.Visible : Visibility.Collapsed;
        CreditsExhaustedWarning.Visibility = credits.IsExhausted ? Visibility.Visible : Visibility.Collapsed;

        CreditsRemainingText.Text = $"{credits.CreditsRemaining:F1}";
        CreditsCostPerMinuteText.Text = $"~{credits.CreditsPerMinute:F1} credits";
        CreditsAccountTypeText.Text = credits.AccountType;

        if (credits.IsLicensed && !string.IsNullOrEmpty(credits.CustomerId))
        {
            CreditsCustomerIdPanel.Visibility = Visibility.Visible;
            var displayId = credits.CustomerId.Length > 20
                ? credits.CustomerId[..17] + "..."
                : credits.CustomerId;
            CreditsCustomerIdText.Text = displayId;
        }
        else
        {
            CreditsCustomerIdPanel.Visibility = Visibility.Collapsed;
        }

        if (credits.IsAnonymous && !string.IsNullOrEmpty(credits.FormattedResetTime))
        {
            CreditsDailyResetPanel.Visibility = Visibility.Visible;
            CreditsDailyResetText.Text = credits.FormattedResetTime;
        }
        else
        {
            CreditsDailyResetPanel.Visibility = Visibility.Collapsed;
        }

        // Keep the account-key row in sync with the current identifier.
        UpdateKeyRow();

        LoggingService.Debug($"CloudAccountSettingsPage: Display updated - {credits.FormattedBalance}");
    }

    private void UpdateCreditsErrorState()
    {
        var manager = HyperWhisperCloudManager.Instance;

        if (manager.HasError && !manager.HasCredits)
        {
            CreditsErrorPanel.Visibility = Visibility.Visible;
            CreditsErrorText.Text = manager.LastError ?? "Failed to load credits";
            CreditsDisplayPanel.Visibility = Visibility.Collapsed;
            CreditsAccountCard.Visibility = Visibility.Collapsed;
        }
        else
        {
            CreditsErrorPanel.Visibility = Visibility.Collapsed;
        }

        CreditsLoadingPanel.Visibility = Visibility.Collapsed;
        CreditsRefreshButton.IsEnabled = true;
    }

    // =========================================================================
    // ACCOUNT KEY ROW
    // =========================================================================

    private void UpdateKeyRow()
    {
        var (identifier, isLicensed) = LicenseManager.Instance.GetTranscriptionIdentifier();

        // Customer email row (account info card) — collapse when the validation
        // didn't return one.
        var email = LicenseManager.Instance.CustomerEmail;
        CloudEmailText.Text = email ?? string.Empty;
        CloudEmailPanel.Visibility = isLicensed && !string.IsNullOrEmpty(email)
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (!isLicensed || string.IsNullOrEmpty(identifier))
        {
            CloudKeyValueText.Text = string.Empty;
            return;
        }

        CloudKeyValueText.Text = _keyRevealed ? identifier : MaskKey(identifier);
        CloudKeyRevealGlyph.Text = _keyRevealed ? HideGlyph : RevealGlyph;
        ToggleRevealKeyButton.ToolTip = Loc.S(_keyRevealed ? "settings.cloud.key.hide" : "settings.cloud.key.reveal");
    }

    private void ToggleRevealKey_Click(object sender, RoutedEventArgs e)
    {
        _keyRevealed = !_keyRevealed;
        UpdateKeyRow();
    }

    private async void CopyKey_Click(object sender, RoutedEventArgs e)
    {
        var (identifier, isLicensed) = LicenseManager.Instance.GetTranscriptionIdentifier();

        if (!isLicensed || string.IsNullOrEmpty(identifier))
            return;

        try
        {
            System.Windows.Clipboard.SetText(identifier);
        }
        catch (Exception ex)
        {
            LoggingService.Error($"CloudAccountSettingsPage: Failed to copy account key: {ex.Message}");
            return;
        }

        CloudKeyCopyGlyph.Text = CheckGlyph;
        await Task.Delay(1500);
        CloudKeyCopyGlyph.Text = CopyGlyph;
    }

    /// <summary>
    /// Masks every character with a bullet while keeping dashes, e.g.
    /// <c>HW-7F3K-9QXM</c> → <c>••-••••-••••</c>.
    /// </summary>
    private static string MaskKey(string key)
        => new string(key.Select(c => c == '-' ? '-' : '•').ToArray());

    // =========================================================================
    // BUTTON HANDLERS
    // =========================================================================

    private async void CreditsRefresh_Click(object sender, RoutedEventArgs e)
    {
        LoggingService.Debug("CloudAccountSettingsPage: Refresh clicked");
        await FetchAndDisplayCreditsAsync(forceRefresh: true);
    }

    private async void CreditsAddCredits_Click(object sender, RoutedEventArgs e)
    {
        // A licensed user's URL needs a request first, so a second click can land meanwhile.
        if (_isOpeningCreditsPage)
        {
            return;
        }

        _isOpeningCreditsPage = true;
        LoggingService.Info("CloudAccountSettingsPage: Opening credits purchase page");

        try
        {
            var url = await LicenseManager.Instance.GetCreditsPurchaseUrlAsync();
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
            // A quick reply can arrive between the two halves of a double click.
            await Task.Delay(500);
        }
        catch (Exception ex)
        {
            LoggingService.Error($"CloudAccountSettingsPage: Failed to open credits page: {ex.Message}");
            WpfMessageBox.Show(
                Loc.S("settings.general.support.openFailed", ex.Message),
                Loc.S("common.error"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _isOpeningCreditsPage = false;
        }
    }

    private void ManageBilling_Click(object sender, RoutedEventArgs e)
    {
        if (!LicenseManager.Instance.OpenUserPortal(out var errorMessage))
        {
            WpfMessageBox.Show(
                Loc.S("settings.general.support.openFailed", errorMessage ?? ""),
                Loc.S("common.error"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private async void ActivateLicense_Click(object sender, RoutedEventArgs e)
    {
        // Trimmed: a key pasted from an email with a trailing newline is sent without it.
        var licenseKey = AccountKeyFormat.Normalize(LicenseKeyBox.Text);

        if (string.IsNullOrEmpty(licenseKey))
        {
            ShowLicenseError(Loc.S("license.error.enterKey"));
            return;
        }

        // #1489: the button is already off for this text; a stray click sends nothing.
        if (!AccountKeyFormat.IsPlausible(licenseKey))
        {
            UpdateActivateState();
            return;
        }

        _isActivating = true;
        ActivateLicenseButton.IsEnabled = false;
        ActivateLicenseButton.Content = Loc.S("license.button.activating");
        LicenseErrorText.Visibility = Visibility.Collapsed;

        try
        {
            var result = await LicenseManager.Instance.ActivateLicenseAsync(licenseKey);

            if (result.IsValid)
            {
                LicenseKeyBox.Text = "";
                // LicenseStatusChanged flips us to the licensed layout and fetches credits.
                RefreshUI();
                LoggingService.Info("CloudAccountSettingsPage: License activated successfully");
            }
            else
            {
                ShowLicenseError(result.ErrorMessage ?? "License validation failed.");
            }
        }
        catch (Exception ex)
        {
            ShowLicenseError($"Activation failed: {ex.Message}");
            LoggingService.Error($"CloudAccountSettingsPage: License activation failed: {ex.Message}");
        }
        finally
        {
            _isActivating = false;
            ActivateLicenseButton.Content = Loc.S("license.button.activate");
            UpdateActivateState();
        }
    }

    private void DeactivateLicense_Click(object sender, RoutedEventArgs e)
    {
        var result = WpfMessageBox.Show(
            Loc.S("settings.license.deactivate.confirm.message"),
            Loc.S("settings.license.deactivate.confirm.title"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result == MessageBoxResult.Yes)
        {
            LicenseManager.Instance.DeactivateLicense();
            RefreshUI();
            LoggingService.Info("CloudAccountSettingsPage: License deactivated");
        }
    }

    // An activation error describes the key that was submitted; once the user
    // edits that key, it no longer applies.
    private void LicenseKeyBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        LicenseErrorText.Visibility = Visibility.Collapsed;
        UpdateActivateState();
    }

    /// <summary>True while an activation started from this page is in flight.</summary>
    private bool _isActivating;

    /// <summary>
    /// #1489: Activate is on only for text that could be a key (<see cref="AccountKeyFormat"/>),
    /// and the hint under the field shows for text that cannot be one. An empty field shows no
    /// hint; the disabled button is enough there.
    /// </summary>
    private void UpdateActivateState()
    {
        var text = LicenseKeyBox.Text;
        ActivateLicenseButton.IsEnabled = !_isActivating && AccountKeyFormat.IsPlausible(text);
        LicenseKeyFormatHint.Visibility = AccountKeyFormat.ShowsHint(text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void ShowLicenseError(string message)
    {
        LicenseErrorText.Text = message;
        LicenseErrorText.Visibility = Visibility.Visible;
    }
}
