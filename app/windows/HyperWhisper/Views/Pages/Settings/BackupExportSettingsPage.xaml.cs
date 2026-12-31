using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using HyperWhisper.Localization;
using HyperWhisper.Services;
using HyperWhisper.Views.Windows;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace HyperWhisper.Views.Pages.Settings;

public partial class BackupExportSettingsPage : Page
{
    /// <summary>Path of the backup file currently staged for selective import.</summary>
    private string? _pendingImportPath;

    public BackupExportSettingsPage()
    {
        InitializeComponent();

        // Vocabulary export label carries the live count for context.
        RefreshVocabularyExportLabel();

        // Attach selection handlers only after InitializeComponent has created the
        // complete control tree. XAML-level Checked handlers can run while BAML is
        // still constructing later siblings, which makes field access order-dependent.
        AttachExportSectionHandlers();
        UpdateExportButtonState();
    }

    // =========================================================================
    // EXPORT
    // =========================================================================

    private void ExportSection_Changed(object sender, RoutedEventArgs e)
    {
        UpdateExportButtonState();
    }

    /// <summary>
    /// Re-reads the live vocabulary count into the export checkbox label. This is the
    /// number the user reads before ticking Vocabulary and exporting, so it has to
    /// follow anything on this page that changes the vocabulary — the import card is
    /// a few pixels below it.
    /// </summary>
    private void RefreshVocabularyExportLabel()
    {
        var vocabCount = VocabularyService.Instance.GetAll().Count;
        ExportVocabularyCheckbox.Content =
            Loc.S("settings.backup.export.section.vocabulary", vocabCount);
    }

    private void AttachExportSectionHandlers()
    {
        ExportSettingsCheckbox.Checked += ExportSection_Changed;
        ExportSettingsCheckbox.Unchecked += ExportSection_Changed;
        ExportModesCheckbox.Checked += ExportSection_Changed;
        ExportModesCheckbox.Unchecked += ExportSection_Changed;
        ExportVocabularyCheckbox.Checked += ExportSection_Changed;
        ExportVocabularyCheckbox.Unchecked += ExportSection_Changed;
        IncludeApiKeysCheckbox.Checked += ExportSection_Changed;
        IncludeApiKeysCheckbox.Unchecked += ExportSection_Changed;
    }

    private void UpdateExportButtonState()
    {
        ExportButton.IsEnabled = BuildExportSelection().HasAnySection;
    }

    private BackupExportSelection BuildExportSelection()
    {
        return new BackupExportSelection
        {
            IncludeSettings = ExportSettingsCheckbox.IsChecked == true,
            IncludeModes = ExportModesCheckbox.IsChecked == true,
            IncludeVocabulary = ExportVocabularyCheckbox.IsChecked == true,
            IncludeApiKeys = IncludeApiKeysCheckbox.IsChecked == true
        };
    }

    private async void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        var selection = BuildExportSelection();
        if (!selection.HasAnySection)
            return;

        // No extension here — DefaultExt (.hwbackup.json) is appended by the dialog,
        // matching the legacy backup filename behavior.
        var defaultFileName = selection.IsVocabularyOnly
            ? $"HyperWhisper Vocabulary {System.DateTime.Now:yyyy-MM-dd}"
            : $"HyperWhisper-Backup-{System.DateTime.Now:yyyy-MM-dd}";

        var dialog = new SaveFileDialog
        {
            Title = Loc.S("settings.backup.export.dialogTitle"),
            Filter = Loc.S("settings.backup.fileFilter.universal"),
            FileName = defaultFileName,
            DefaultExt = ".hwbackup.json"
        };

        if (dialog.ShowDialog() != true)
            return;

        var filePath = dialog.FileName;

        ExportButton.IsEnabled = false;
        ExportButton.Content = Loc.S("settings.backup.export.exporting");
        ShowStatus(ExportStatusText, "", isError: false);

        var result = await Task.Run(() => BackupService.Instance.Export(filePath, selection));

        ExportButton.Content = Loc.S("settings.backup.export.button");
        UpdateExportButtonState();

        if (result.IsSuccess)
            ShowStatus(ExportStatusText, Loc.S("settings.backup.export.success"), isError: false);
        else
            ShowStatus(ExportStatusText, result.Error!, isError: true);
    }

    // =========================================================================
    // IMPORT (selective, merge-only)
    // =========================================================================

    private void ChooseFileButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Loc.S("settings.backup.import.dialogTitle"),
            Filter = Loc.S("settings.backup.fileFilter.universal"),
            DefaultExt = ".hwbackup.json"
        };

        if (dialog.ShowDialog() != true)
            return;

        var filePath = dialog.FileName;
        ShowStatus(ImportStatusText, "", isError: false);

        var inspectResult = BackupService.Instance.Inspect(filePath);
        if (inspectResult.IsFailure)
        {
            _pendingImportPath = null;
            ImportSelectionPanel.Visibility = Visibility.Collapsed;
            ShowStatus(ImportStatusText, inspectResult.Error!, isError: true);
            return;
        }

        _pendingImportPath = filePath;
        PopulateImportSelection(inspectResult.Value!);
    }

    private void PopulateImportSelection(BackupContents contents)
    {
        ImportContainsText.Text = Loc.S("settings.backup.import.contains");

        ConfigureSectionCheckbox(ImportSettingsCheckbox, contents.HasSettings);
        ConfigureSectionCheckbox(ImportModesCheckbox, contents.HasModes);
        ConfigureSectionCheckbox(ImportVocabularyCheckbox, contents.HasVocabulary);
        ConfigureSectionCheckbox(ImportApiKeysCheckbox, contents.HasApiKeys);

        // Vocabulary label carries the count present in the file.
        ImportVocabularyCheckbox.Content =
            Loc.S("settings.backup.import.section.vocabulary", contents.VocabularyCount);

        // Conflict policy only matters when vocabulary is present and selectable.
        // Reset to the safe default (Skip) for every newly populated file so a "Replace"
        // choice from a previous import never silently carries over to the next one.
        VocabConflictSkipRadio.IsChecked = true;
        VocabConflictReplaceRadio.IsChecked = false;
        VocabConflictPanel.Visibility = contents.HasVocabulary
            ? Visibility.Visible
            : Visibility.Collapsed;

        ImportSelectionPanel.Visibility = Visibility.Visible;
    }

    private static void ConfigureSectionCheckbox(WpfCheckBox checkbox, bool present)
    {
        checkbox.IsEnabled = present;
        checkbox.IsChecked = present;
    }

    private async void ImportSelectedButton_Click(object sender, RoutedEventArgs e)
    {
        var filePath = _pendingImportPath;
        if (string.IsNullOrEmpty(filePath))
            return;

        var selection = new ImportSelection
        {
            IncludeSettings = ImportSettingsCheckbox.IsEnabled && ImportSettingsCheckbox.IsChecked == true,
            IncludeModes = ImportModesCheckbox.IsEnabled && ImportModesCheckbox.IsChecked == true,
            IncludeVocabulary = ImportVocabularyCheckbox.IsEnabled && ImportVocabularyCheckbox.IsChecked == true,
            IncludeApiKeys = ImportApiKeysCheckbox.IsEnabled && ImportApiKeysCheckbox.IsChecked == true,
            VocabularyConflict = VocabConflictReplaceRadio.IsChecked == true
                ? VocabConflict.Replace
                : VocabConflict.Skip
        };

        if (!selection.IncludeSettings && !selection.IncludeModes
            && !selection.IncludeVocabulary && !selection.IncludeApiKeys)
        {
            ShowStatus(ImportStatusText, Loc.S("settings.backup.import.nothingSelected"), isError: true);
            return;
        }

        // Pre-merge confirmation for vocabulary (Add N new, M conflicts).
        if (selection.IncludeVocabulary)
        {
            var preview = BackupService.Instance.PreviewVocabularyMerge(filePath);
            if (preview.IsFailure)
            {
                ShowStatus(ImportStatusText, preview.Error!, isError: true);
                return;
            }

            var confirm = WpfMessageBox.Show(
                Loc.S("settings.backup.import.premerge.message",
                    preview.Value!.NewCount, preview.Value!.ConflictCount),
                Loc.S("settings.backup.import.premerge.title"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm != MessageBoxResult.Yes)
                return;
        }

        ImportSelectedButton.IsEnabled = false;
        ImportSelectedButton.Content = Loc.S("settings.backup.import.importing");
        ShowStatus(ImportStatusText, "", isError: false);

        var result = await Task.Run(() => BackupService.Instance.ImportSelective(filePath, selection));

        ImportSelectedButton.IsEnabled = true;
        ImportSelectedButton.Content = Loc.S("settings.backup.import.applyButton");

        if (result.IsSuccess)
        {
            ApplyImportSuccess(result.Value!, selection);
            await OfferLocalModelDownloadsAsync(result.Value!);
        }
        else
        {
            ShowStatus(ImportStatusText, result.Error!, isError: true);
        }
    }

    /// <summary>
    /// Offers the on-device models the restored modes use and this PC lacks (macOS parity). A
    /// failure here is only logged: the restore itself is done.
    /// </summary>
    private async Task OfferLocalModelDownloadsAsync(ImportSummary result)
    {
        try
        {
            var (modeCount, models) = await Task.Run(() => RestoredModeDownloads.Find(result.RestoredModes));
            if (models.Count == 0 || Window.GetWindow(this) is not { IsVisible: true } owner) return;

            var window = new LocalModelsDownloadWindow(modeCount, models) { Owner = owner };
            if (window.ShowDialog() != true) return;
            foreach (var model in models) ModelDownloadService.Instance.TryStartDownload(model);
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"BackupExportSettingsPage: Could not offer the missing local models: {ex.Message}");
        }
    }

    /// <summary>
    /// What THIS PAGE owes the user once an import has landed: the summary line, the
    /// collapsed selection panel, and an export label that matches the vocabulary the
    /// import just changed. Split out from the click handler, which cannot be reached
    /// without a file dialog and a modal confirmation.
    /// </summary>
    /// <remarks>
    /// Scoped to this page on purpose. The same import also writes modes; the tray
    /// menus and the status bar learn of those from the ModeChanged that
    /// <see cref="BackupService"/> raises after its commit (issue #1592).
    /// </remarks>
    // internal (not private): test seam for HyperWhisper.SmokeTests via
    // InternalsVisibleTo (see HyperWhisper.csproj) - no other accessibility
    // change is intended.
    internal void ApplyImportSuccess(ImportSummary result, ImportSelection? selection = null)
    {
        // A section the user picked that did not land (the settings step threw, or a
        // key could not be written to Credential Manager) turns the line into a
        // warning: the import still committed what it could, but it was not a plain
        // success (#2377).
        var hadFailure = ImportHadFailure(result, selection);
        ShowStatus(ImportStatusText,
            Loc.S(hadFailure ? "settings.backup.import.partial" : "settings.backup.import.success",
                BuildImportSummary(result, selection)),
            isError: hadFailure);
        ImportSelectionPanel.Visibility = Visibility.Collapsed;
        _pendingImportPath = null;

        // The import just changed the vocabulary the export label counts, and that
        // label is on this same screen. Without this it keeps the number the page was
        // constructed with until the user navigates away and back.
        RefreshVocabularyExportLabel();
    }

    /// <summary>
    /// The part of the success line that says what landed. The mode and vocabulary
    /// counts appear only when the user picked one of those sections, so a
    /// settings-only import says the settings were restored instead of reading
    /// "Modes: 0, vocabulary added: 0" as if nothing happened (#1415, the Windows
    /// twin of macOS #1406). The settings and API-key sections each say whether they
    /// landed (#2377). With no selection, or when nothing else would be said, the
    /// counts are shown as before, so the line never reads as a bare success.
    /// </summary>
    /// <remarks>
    /// A section checkbox is enabled only when the backup carries that section
    /// (<see cref="BackupContents"/>), so a picked section whose flag is false is a
    /// section that failed, not one the backup lacked.
    /// </remarks>
    internal static string BuildImportSummary(ImportSummary result, ImportSelection? selection)
    {
        var parts = new List<string>();
        if (result.SettingsImported)
            parts.Add(Loc.S("settings.backup.import.summary.settings"));
        else if (selection?.IncludeSettings == true)
            parts.Add(Loc.S("settings.backup.import.summary.settingsFailed"));
        if (result.CustomEndpointKeysRemoved > 0)
            parts.Add(Loc.S("settings.backup.import.summary.endpointKeysRemoved"));
        if (result.CustomEndpointsNotApplied > 0)
            parts.Add(Loc.S("settings.backup.import.summary.endpointsNotApplied"));
        var apiKeys = selection?.IncludeApiKeys == true
            ? Loc.S(!result.ApiKeysImported
                ? "settings.backup.import.summary.apiKeysFailed"
                : result.ApiKeysInBackup > 0
                    ? "settings.backup.import.summary.apiKeys"
                    : "settings.backup.import.summary.apiKeysNone")
            : null;
        if (selection is null || selection.IncludeModes || selection.IncludeVocabulary
            || (parts.Count == 0 && apiKeys is null))
            parts.Add(Loc.S("settings.backup.import.summary",
                result.ModesImported, result.VocabularyAdded, result.VocabularyConflicts));
        if (apiKeys is not null)
            parts.Add(apiKeys);
        return string.Join(" ", parts);
    }

    /// <summary>
    /// True when a section the user picked did not land: the settings step failed
    /// (<see cref="BackupService"/> logs it and carries on), or one or more API keys
    /// could not be written. The import is then reported as one with problems.
    /// </summary>
    internal static bool ImportHadFailure(ImportSummary result, ImportSelection? selection) =>
        selection is not null
        && ((selection.IncludeSettings && (!result.SettingsImported || result.CustomEndpointsNotApplied > 0))
            || (selection.IncludeApiKeys && !result.ApiKeysImported));

    private static void ShowStatus(TextBlock textBlock, string message, bool isError)
    {
        if (string.IsNullOrEmpty(message))
        {
            textBlock.Visibility = Visibility.Collapsed;
            return;
        }

        textBlock.Text = message;
        if (isError)
            textBlock.Foreground = System.Windows.Media.Brushes.OrangeRed;
        else
            textBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        textBlock.Visibility = Visibility.Visible;
    }
}
