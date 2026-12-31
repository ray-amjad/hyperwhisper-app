// STORAGE SETTINGS PAGE - AUTO-DELETE TIME AND NEXT CHECK

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using HyperWhisper.Localization;
using HyperWhisper.Services.AppShell;
using HyperWhisper.SharedCore;

namespace HyperWhisper.Views.Pages.Settings;

public partial class StorageSettingsPage
{
    private readonly DispatcherTimer _countdownTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTime? _shownNextCleanup;

    /// <summary>Shows the stored number and unit without writing either. Internal for the smoke test.</summary>
    internal void LoadAutoDeleteTime()
    {
        AutoDeleteValueTextBox.Text = _settingsService.AutoDeleteValue.ToString();

        AutoDeleteUnitComboBox.SelectionChanged -= AutoDeleteUnit_SelectionChanged;
        foreach (ComboBoxItem item in AutoDeleteUnitComboBox.Items)
            item.IsSelected = AutoDeletePlan.UnitFrom((string)item.Tag) == _settingsService.AutoDeleteTimeUnit;
        AutoDeleteUnitComboBox.SelectionChanged += AutoDeleteUnit_SelectionChanged;
    }

    private void AutoDeleteValue_LostFocus(object sender, RoutedEventArgs e) =>
        SaveAutoDeleteTime(_settingsService.AutoDeleteTimeUnit);

    private void AutoDeleteUnit_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AutoDeleteUnitComboBox.SelectedItem is ComboBoxItem { Tag: string unit })
            SaveAutoDeleteTime(AutoDeletePlan.UnitFrom(unit));
    }

    /// <summary>Saves the typed number with this unit and shows what was stored: a number out of range is held to it.</summary>
    private void SaveAutoDeleteTime(PortableRetentionUnit unit)
    {
        // More digits than an int holds are above every limit, not a typing mistake.
        var typed = long.TryParse(AutoDeleteValueTextBox.Text, out var number)
            ? (int)Math.Clamp(number, 1, int.MaxValue)
            : _settingsService.AutoDeleteValue;

        _settingsService.SetAutoDeleteAfter(unit, typed);
        AutoDeleteValueTextBox.Text = _settingsService.AutoDeleteValue.ToString();
        UpdateNextCleanup();
    }

    private void StartCountdown()
    {
        UpdateNextCleanup();
        _countdownTimer.Start();
    }

    /// <summary>
    /// "Next check: 4:07". When the time moves on, a check has just run, so the line about the
    /// last one is written again too.
    /// </summary>
    internal void UpdateNextCleanup()
    {
        var next = _autoDeleteService.NextCleanupTime;
        NextCleanupText.Visibility = next == null ? Visibility.Collapsed : Visibility.Visible;
        if (next is not { } time || !_settingsService.AutoDeleteEnabled) return;

        NextCleanupText.Text = Countdown.Text(time - DateTime.UtcNow) is { } left
            ? Loc.S("settings.storage.autoDelete.nextCheck", left)
            : Loc.S("settings.storage.autoDelete.nextCheck.now");

        if (_shownNextCleanup != time)
        {
            _shownNextCleanup = time;
            UpdateLastCleanupInfo();
        }
    }
}
