// SHORTCUTS SETTINGS PAGE
// Handles global shortcuts and push-to-talk configuration.

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using HyperWhisper.Data.Entities;
using HyperWhisper.Models;
using HyperWhisper.Services;
using HyperWhisper.Views.Controls;
using Forms = System.Windows.Forms;

namespace HyperWhisper.Views.Pages.Settings;

public partial class ShortcutsSettingsPage : Page
{
    private readonly SettingsService _settingsService = SettingsService.Instance;
    private ViewModels.MainViewModel? _mainViewModel;

    public ShortcutsSettingsPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_mainViewModel != null)
        {
            _mainViewModel.PropertyChanged -= OnMainViewModelPropertyChanged;
        }

        _mainViewModel = Window.GetWindow(this)?.DataContext as ViewModels.MainViewModel;
        if (_mainViewModel != null)
        {
            _mainViewModel.PropertyChanged += OnMainViewModelPropertyChanged;
        }

        _settingsService.SettingsChanged -= OnSettingsChanged;
        _settingsService.SettingsChanged += OnSettingsChanged;

        LoadShortcutSettings();
        MigrateModifierOnlyShortcuts(); // Auto-fix bad shortcuts
        UpdateConflictBanner();
        UpdatePushToTalkVisibility();
        UpdateStreamingShortcutVisibility();
        LoadQuickCaptureSettings();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _settingsService.SettingsChanged -= OnSettingsChanged;

        if (_mainViewModel != null)
        {
            _mainViewModel.PropertyChanged -= OnMainViewModelPropertyChanged;
            _mainViewModel = null;
        }
    }

    private void OnMainViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ViewModels.MainViewModel.HasShortcutConflicts)
            or nameof(ViewModels.MainViewModel.ShortcutConflictMessage))
        {
            Dispatcher.Invoke(UpdateConflictBanner);
        }
    }

    /// <summary>
    /// StreamingEnabled can change while this page is open - the Local API's mode
    /// endpoints and a backup restore both set it - so the Streaming row follows
    /// SettingsChanged rather than waiting for the next Loaded.
    /// </summary>
    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.Invoke(UpdateStreamingShortcutVisibility);
    }

    private void UpdateConflictBanner()
    {
        if (Window.GetWindow(this)?.DataContext is ViewModels.MainViewModel vm && vm.HasShortcutConflicts)
        {
            ShortcutConflictBanner.Visibility = Visibility.Visible;
            ShortcutConflictText.Text = vm.ShortcutConflictMessage;
        }
        else
        {
            ShortcutConflictBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void LoadShortcutSettings()
    {
        var settings = _settingsService;
        ToggleShortcutBox.DisplayText = settings.ToggleShortcut.ToDisplayString();
        CancelShortcutBox.DisplayText = settings.CancelShortcut.ToDisplayString();
        ChangeModeShortcutBox.DisplayText = settings.ChangeModeShortcut.ToDisplayString();
        StreamingShortcutBox.DisplayText = settings.StreamingShortcut.ToDisplayString();

        SetPushToTalkModeSelection(settings.PushToTalk.Mode);
        SetPushToTalkModifierSelection(settings.PushToTalk.Modifier);
        PushToTalkCustomBox.DisplayText = settings.PushToTalk.CustomShortcut?.ToDisplayString()
            ?? Localization.Loc.S("settings.shortcuts.pushToTalk.unassigned");
        PushToTalkDoublePressBox.IsChecked = settings.PushToTalk.DoublePressLock;
    }

    /// <summary>
    /// A recorder captured a chord. It has already rejected single bare modifiers
    /// and duplicates against the other three global shortcuts, so all that is left
    /// is deciding where this role's value goes.
    ///
    /// The switch is what it always was; only the capture, the validation and the
    /// error rendering moved out, into ShortcutRecorderBox, so the onboarding
    /// Permissions step could host a recorder without a second copy of the rules.
    /// </summary>
    private void ShortcutBox_Captured(object sender, ShortcutCapturedEventArgs e)
    {
        switch (e.Role)
        {
            case "Toggle":
                _settingsService.ToggleShortcut = e.Shortcut;
                break;
            case "Cancel":
                _settingsService.CancelShortcut = e.Shortcut;
                break;
            case "ChangeMode":
                _settingsService.ChangeModeShortcut = e.Shortcut;
                break;
            case "Streaming":
                _settingsService.StreamingShortcut = e.Shortcut;
                break;
            case "QuickCapture":
                _settingsService.QuickCaptureShortcut = e.Shortcut;
                UpdateQuickCaptureShortcutConflict();
                break;
            case "PushToTalkCustom":
                UpdatePushToTalkSetting(p =>
                {
                    p.CustomShortcut = e.Shortcut;
                    p.Mode = PushToTalkMode.Custom;
                });
                SetPushToTalkModeSelection(PushToTalkMode.Custom);
                UpdatePushToTalkVisibility();
                break;
        }
    }

    /// <summary>
    /// Detects and auto-migrates unsafe shortcuts back to defaults: a single bare
    /// modifier, or a bare typing key such as Tab, K or Shift+Tab (#2114; settings
    /// load applies the same rule first). Intentional multi-modifier chords such as
    /// Ctrl+Alt and Ctrl+Win are valid.
    /// </summary>
    private void MigrateModifierOnlyShortcuts()
    {
        bool migrated = false;

        // Check Toggle shortcut
        if (ShortcutValidationService.IsUnsafeStoredActionShortcut(_settingsService.ToggleShortcut))
        {
            LoggingService.Warn($"Toggle shortcut would fire while the user types ({_settingsService.ToggleShortcut.ToDisplayString()}). Auto-migrating to default.");
            _settingsService.ToggleShortcut = SettingsService.DefaultActionShortcut("Toggle");
            ToggleShortcutBox.DisplayText = _settingsService.ToggleShortcut.ToDisplayString();
            migrated = true;
        }

        // Check Cancel shortcut
        if (ShortcutValidationService.IsUnsafeStoredActionShortcut(_settingsService.CancelShortcut))
        {
            LoggingService.Warn($"Cancel shortcut would fire while the user types ({_settingsService.CancelShortcut.ToDisplayString()}). Auto-migrating to default.");
            _settingsService.CancelShortcut = SettingsService.DefaultActionShortcut("Cancel");
            CancelShortcutBox.DisplayText = _settingsService.CancelShortcut.ToDisplayString();
            migrated = true;
        }

        // Check ChangeMode shortcut
        if (ShortcutValidationService.IsUnsafeStoredActionShortcut(_settingsService.ChangeModeShortcut))
        {
            LoggingService.Warn($"ChangeMode shortcut would fire while the user types ({_settingsService.ChangeModeShortcut.ToDisplayString()}). Auto-migrating to default.");
            _settingsService.ChangeModeShortcut = SettingsService.DefaultActionShortcut("ChangeMode");
            ChangeModeShortcutBox.DisplayText = _settingsService.ChangeModeShortcut.ToDisplayString();
            migrated = true;
        }

        if (ShortcutValidationService.IsUnsafeStoredActionShortcut(_settingsService.StreamingShortcut))
        {
            LoggingService.Warn($"Streaming shortcut would fire while the user types ({_settingsService.StreamingShortcut.ToDisplayString()}). Auto-migrating to default.");
            _settingsService.StreamingShortcut = SettingsService.DefaultActionShortcut("Streaming");
            StreamingShortcutBox.DisplayText = _settingsService.StreamingShortcut.ToDisplayString();
            migrated = true;
        }

        if (migrated)
        {
            LoggingService.Info("Auto-migrated unsafe shortcuts to defaults");
            // Note: Settings are automatically saved by the property setters
        }
    }

    private void PushToTalkModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var mode = GetSelectedPushToTalkMode();
        UpdatePushToTalkSetting(p => p.Mode = mode);
        UpdatePushToTalkVisibility();
    }

    private void PushToTalkModifierBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var modifier = (PushToTalkModifierBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "LeftAlt";
        UpdatePushToTalkSetting(p => p.Modifier = modifier);
    }

    private void PushToTalkDoublePressBox_Checked(object sender, RoutedEventArgs e)
    {
        UpdatePushToTalkSetting(p => p.DoublePressLock = true);
    }

    private void PushToTalkDoublePressBox_Unchecked(object sender, RoutedEventArgs e)
    {
        UpdatePushToTalkSetting(p => p.DoublePressLock = false);
    }

    private void ResetShortcuts_Click(object sender, RoutedEventArgs e)
    {
        _settingsService.ResetShortcutsToDefaults();
        LoadShortcutSettings();
        LoadQuickCaptureSettings();
        UpdatePushToTalkVisibility();
    }

    private void UpdatePushToTalkVisibility()
    {
        var mode = GetSelectedPushToTalkMode();
        var modifierVisibility = mode == PushToTalkMode.Modifier ? Visibility.Visible : Visibility.Collapsed;
        var customVisibility = mode == PushToTalkMode.Custom ? Visibility.Visible : Visibility.Collapsed;

        PushToTalkModifierRow.Visibility = modifierVisibility;
        PushToTalkModifierBox.Visibility = modifierVisibility;
        PushToTalkCustomRow.Visibility = customVisibility;
        PushToTalkCustomBox.Visibility = customVisibility;
        PushToTalkDoublePressPanel.Visibility = mode == PushToTalkMode.Modifier
            ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// The streaming chord is registered only while streaming is on
    /// (MainViewModel.RegisterShortcutsFromSettings), so hide its row while it is
    /// off, as the Streaming page does. Loaded re-runs this after the user toggles
    /// streaming on that page and navigates back; SettingsChanged covers a change
    /// made while this page is open.
    /// </summary>
    private void UpdateStreamingShortcutVisibility()
    {
        var visibility = _settingsService.StreamingEnabled ? Visibility.Visible : Visibility.Collapsed;
        StreamingShortcutSeparator.Visibility = visibility;
        StreamingShortcutRow.Visibility = visibility;
    }

    // =========================================================================
    // QUICK CAPTURE (macOS ShortcutsSettingsSection.quickCaptureCard)
    // =========================================================================

    /// <summary>Guards the mode picker while it is being filled from settings.</summary>
    private bool _loadingQuickCapture;

    private void LoadQuickCaptureSettings()
    {
        _loadingQuickCapture = true;
        try
        {
            QuickCaptureEnabledBox.IsChecked = _settingsService.QuickCaptureEnabled;
            var shortcut = _settingsService.QuickCaptureShortcut;
            QuickCaptureShortcutBox.DisplayText = shortcut.IsEmpty
                ? Localization.Loc.S("settings.shortcuts.pushToTalk.unassigned")
                : shortcut.ToDisplayString();
            QuickCaptureFolderText.Text = _settingsService.QuickCaptureFolder;
            LoadQuickCaptureModes();
            UpdateQuickCaptureVisibility();
        }
        finally
        {
            _loadingQuickCapture = false;
        }
    }

    /// <summary>
    /// "Selected mode" (empty tag, resolved when the shortcut fires), then every
    /// Mode. A pinned Mode that was deleted falls back to "Selected mode".
    /// </summary>
    private void LoadQuickCaptureModes()
    {
        QuickCaptureModeBox.Items.Clear();
        QuickCaptureModeBox.Items.Add(new ComboBoxItem
        {
            Content = Localization.Loc.S("settings.shortcuts.quickCapture.mode.current"),
            Tag = string.Empty,
        });

        List<Mode> modes;
        try
        {
            modes = ModeService.Instance.GetAllModes();
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"ShortcutsSettingsPage: could not list modes for Quick Capture: {ex.Message}");
            modes = new List<Mode>();
        }

        var pinned = _settingsService.QuickCaptureModeId;
        var selectedIndex = 0;
        foreach (var mode in modes)
        {
            var tag = mode.Id.ToString();
            QuickCaptureModeBox.Items.Add(new ComboBoxItem { Content = mode.Name, Tag = tag });
            if (string.Equals(tag, pinned, StringComparison.OrdinalIgnoreCase))
                selectedIndex = QuickCaptureModeBox.Items.Count - 1;
        }
        QuickCaptureModeBox.SelectedIndex = selectedIndex;
    }

    private void UpdateQuickCaptureVisibility()
    {
        QuickCaptureDetailsPanel.Visibility = _settingsService.QuickCaptureEnabled
            ? Visibility.Visible : Visibility.Collapsed;
        UpdateQuickCaptureShortcutConflict();
    }

    /// <summary>
    /// The Quick Capture chord claims its key only while the feature is on, so a
    /// chord given to another action meanwhile clashes the moment it is turned
    /// back on. Show that on the row (MainViewModel does not register it).
    /// </summary>
    private void UpdateQuickCaptureShortcutConflict()
    {
        QuickCaptureShortcutBox.StandingError = _settingsService.QuickCaptureEnabled
            ? ShortcutValidationService.ValidateDuplicate(
                _settingsService.QuickCaptureShortcut,
                "QuickCapture",
                _settingsService.ToggleShortcut,
                _settingsService.CancelShortcut,
                _settingsService.ChangeModeShortcut,
                _settingsService.StreamingEnabled ? _settingsService.StreamingShortcut : new KeyboardShortcut())
            : null;
    }

    private void QuickCaptureEnabledBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingQuickCapture) return;
        _settingsService.QuickCaptureEnabled = QuickCaptureEnabledBox.IsChecked == true;
        UpdateQuickCaptureVisibility();
    }

    private void QuickCaptureModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingQuickCapture) return;
        var tag = (QuickCaptureModeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;
        _settingsService.QuickCaptureModeId = tag;
    }

    private void ChooseQuickCaptureFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new Forms.FolderBrowserDialog
        {
            Description = Localization.Loc.S("settings.shortcuts.quickCapture.folder.subtitle"),
            SelectedPath = _settingsService.QuickCaptureFolder,
            ShowNewFolderButton = true,
        };

        if (dialog.ShowDialog() != Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath))
            return;

        _settingsService.QuickCaptureFolder = dialog.SelectedPath;
        QuickCaptureFolderText.Text = _settingsService.QuickCaptureFolder;
        LoggingService.Info("Settings: Quick Capture folder changed");
    }

    private void ShowQuickCaptureFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = _settingsService.QuickCaptureFolder;
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"ShortcutsSettingsPage: could not open the Quick Capture folder ({ex.GetType().Name})");
            WpfMessageBox.Show(
                Localization.Loc.S("settings.shortcuts.quickCapture.folder.openFailed", ex.Message),
                Localization.Loc.S("settings.shortcuts.quickCapture.enable.title"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private PushToTalkMode GetSelectedPushToTalkMode()
    {
        var tag = (PushToTalkModeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Disabled";
        return Enum.TryParse<PushToTalkMode>(tag, out var mode) ? mode : PushToTalkMode.Disabled;
    }

    private void SetPushToTalkModeSelection(PushToTalkMode mode)
    {
        foreach (ComboBoxItem item in PushToTalkModeBox.Items)
        {
            if (string.Equals(item.Tag?.ToString(), mode.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                PushToTalkModeBox.SelectedItem = item;
                break;
            }
        }
    }

    private void SetPushToTalkModifierSelection(string modifier)
    {
        foreach (ComboBoxItem item in PushToTalkModifierBox.Items)
        {
            if (string.Equals(item.Tag?.ToString(), modifier, StringComparison.OrdinalIgnoreCase))
            {
                PushToTalkModifierBox.SelectedItem = item;
                return;
            }
        }
        PushToTalkModifierBox.SelectedIndex = 0;
    }

    private void UpdatePushToTalkSetting(Action<PushToTalkSettings> mutator)
    {
        var current = _settingsService.PushToTalk;
        var next = new PushToTalkSettings
        {
            Mode = current.Mode,
            Modifier = current.Modifier,
            DoublePressLock = current.DoublePressLock,
            CustomShortcut = current.CustomShortcut?.Clone()
        };
        mutator(next);
        _settingsService.PushToTalk = next;
    }
}
