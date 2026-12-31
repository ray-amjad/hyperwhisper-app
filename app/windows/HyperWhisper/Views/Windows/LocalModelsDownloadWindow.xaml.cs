using System.Windows;
using HyperWhisper.Localization;
using HyperWhisper.Models;

namespace HyperWhisper.Views.Windows;

/// <summary>
/// After a restore: offers the on-device models the restored modes use and this PC lacks.
/// ShowDialog is true for "Download All"; Escape and closing the window dismiss it.
/// </summary>
public partial class LocalModelsDownloadWindow : Window
{
    public LocalModelsDownloadWindow(int modeCount, IReadOnlyList<LibraryModel> models)
    {
        InitializeComponent();
        MessageText.Text = Loc.S("settings.backup.localDownload.message", modeCount);
        ModelsText.Text = string.Join(Environment.NewLine, models.Select(model =>
            string.IsNullOrEmpty(model.SizeDescription)
                ? model.DisplayName
                : $"{model.DisplayName} · {model.SizeDescription}"));
    }

    private void DownloadAllButton_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
