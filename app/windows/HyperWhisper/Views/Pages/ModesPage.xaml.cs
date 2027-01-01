using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HyperWhisper.Data.Entities;
using HyperWhisper.Localization;
using HyperWhisper.Models;
using HyperWhisper.Services;
using HyperWhisper.Utilities;
using HyperWhisper.Views.Controls;
using HyperWhisper.Views.Windows;

namespace HyperWhisper.Views.Pages;

public partial class ModesPage : Page
{
    private bool _isHandlingSelection;
    private EventHandler<Mode>? _modeChangedHandler;
    private EventHandler<Mode>? _modeSelectedHandler;

    public ModesPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        LoadModes();

        // Subscribe to mode events for real-time updates from tray menu, keyboard shortcuts, etc.
        _modeChangedHandler = (s, mode) => Dispatcher.Invoke(LoadModes);
        _modeSelectedHandler = (s, mode) => Dispatcher.Invoke(() =>
        {
            // Update selection without full reload
            _isHandlingSelection = true;
            var modeToSelect = ModeListBox.ItemsSource?.Cast<Mode>()
                .FirstOrDefault(m => m.Id == mode.Id);
            if (modeToSelect != null)
            {
                ModeListBox.SelectedItem = modeToSelect;
            }
            _isHandlingSelection = false;
        });

        ModeService.Instance.ModeChanged += _modeChangedHandler;
        ModeService.Instance.ModeSelected += _modeSelectedHandler;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // Unsubscribe to prevent memory leaks
        if (_modeChangedHandler != null)
        {
            ModeService.Instance.ModeChanged -= _modeChangedHandler;
            _modeChangedHandler = null;
        }
        if (_modeSelectedHandler != null)
        {
            ModeService.Instance.ModeSelected -= _modeSelectedHandler;
            _modeSelectedHandler = null;
        }
    }

    private void LoadModes()
    {
        var modes = ModeService.Instance.GetAllModes();
        ModeListBox.ItemsSource = modes;

        var selectedMode = ModeService.Instance.GetSelectedMode();
        if (selectedMode != null)
        {
            var modeToSelect = modes.FirstOrDefault(m => m.Id == selectedMode.Id);
            if (modeToSelect != null)
            {
                _isHandlingSelection = true;
                ModeListBox.SelectedItem = modeToSelect;
                _isHandlingSelection = false;
            }
        }
    }

    private void ModeListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isHandlingSelection) return;

        if (ModeListBox.SelectedItem is Mode selectedMode)
        {
            // Set as default (active) mode
            ModeService.Instance.SetSelectedMode(selectedMode.Id);
            
            // Refresh list to update "Default" badge
            LoadModes();
        }
    }

    private void EditMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton button && button.Tag is Mode mode)
        {
            // Stop selection change from happening if it bubbles up (though button handles click)

            var editor = new ModeEditorWindow(mode)
            {
                Owner = Window.GetWindow(this)
            };

            var result = editor.ShowDialog();

            if (result == true)
            {
                LoadModes();
            }
        }
    }

    private void CreateMode_Click(object sender, RoutedEventArgs e)
    {
        var editor = new ModeEditorWindow(isCreateMode: true)
        {
            Owner = Window.GetWindow(this)
        };

        if (editor.ShowDialog() == true)
        {
            LoadModes();
        }
    }

    /// <summary>
    /// Called when a mode card is loaded. Populates provider/model display info dynamically.
    /// </summary>
    private void ModeCard_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Border border || border.DataContext is not Mode mode)
            return;

        // Subscribe before checking disk so a completion cannot fall between
        // the check and registration. Only realized local cards listen.
        if (mode.ProviderType != "cloud")
        {
            ModelDownloadService.Instance.DownloadChanged += OnDownload;
            border.Unloaded += Detach;
        }
        UpdateCard(border, mode);

        void Detach(object sender, RoutedEventArgs args)
        {
            ModelDownloadService.Instance.DownloadChanged -= OnDownload;
            border.Unloaded -= Detach;
        }

        void OnDownload(object? sender, ModelDownloadChangedEventArgs args)
        {
            if (!args.IsCompleted || !args.IsSuccess || Dispatcher.HasShutdownStarted) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (border.DataContext is not Mode current || current.ProviderType == "cloud") return;
                var id = current.LocalEngine == "parakeet"
                    ? $"parakeet-{current.LocalParakeetModel}" : $"whisper-{current.ModelType}";
                if (args.ModelId == id) UpdateCard(border, current);
            });
        }
    }

    private static void UpdateCard(Border border, Mode mode)
    {
        // Find child elements using the visual tree
        var cloudLabel = FindChildByName<TranscriptionLabelView>(border, "CloudModelLabel");
        var localLabel = FindChildByName<TranscriptionLabelView>(border, "LocalModelLabel");
        var localIcon = FindChildByName<TextBlock>(border, "LocalModelIcon");
        var localText = FindChildByName<TextBlock>(border, "LocalModelText");
        var missingBadge = FindChildByName<Border>(border, "ModelMissingBadge");
        if (missingBadge != null)
            missingBadge.Visibility = Visibility.Collapsed;

        if (mode.ProviderType == "cloud")
        {
            // Option A: the model's maker's logo, a route badge (cloud = HyperWhisper Cloud,
            // key = own key) and the model's name. HyperWhisper Cloud used to draw just
            // "HyperWhisper", so nothing said which model it ran.
            if (cloudLabel != null)
                cloudLabel.Label = WindowsTranscriptionLabels.ForMode(mode);
        }
        else
        {
            // Local provider
            // Check for ARM64 - local transcription not available
            if (!PlatformHelper.SupportsLocalTranscription)
            {
                if (localLabel != null)
                    localLabel.Label = null;
                if (localIcon != null)
                {
                    localIcon.Visibility = Visibility.Visible;
                    localIcon.Text = "\uE7BA"; // Warning icon
                    localIcon.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
                }
                if (localText != null)
                {
                    localText.Visibility = Visibility.Visible;
                    localText.Text = Loc.S("modes.arm64.notAvailable");
                    localText.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
                }
                return;
            }

            bool isDownloaded;

            if (mode.LocalEngine == "parakeet")
            {
                var parakeetModel = ParakeetModelInfo.AllModels
                    .FirstOrDefault(m => m.Id == mode.LocalParakeetModel);
                var parakeetService = new ParakeetModelService();
                isDownloaded = parakeetModel != null && parakeetService.IsModelDownloaded(parakeetModel);
            }
            else
            {
                var whisperModel = WhisperModelInfo.AllModels
                    .FirstOrDefault(m => m.Type == mode.ModelType);
                var whisperService = new WhisperModelService();
                isDownloaded = whisperModel != null && whisperService.IsModelDownloaded(whisperModel);
            }

            var missingText = isDownloaded ? null : Loc.S("mode.editor.model.notDownloaded").Trim(' ', '-');
            if (missingText != null && missingBadge?.Child is TextBlock label)
            {
                label.Text = missingText;
                missingBadge.Visibility = Visibility.Visible;
            }

            // Logo (NVIDIA for Parakeet, OpenAI for Whisper) + chip badge + model name, in the
            // on-device green. A model that is not downloaded keeps today's orange marker
            // after the label.
            if (localLabel != null)
                localLabel.Label = WindowsTranscriptionLabels.ForMode(mode);
            if (localText != null)
                localText.Visibility = Visibility.Collapsed;
            if (localIcon != null)
            {
                localIcon.Visibility = isDownloaded ? Visibility.Collapsed : Visibility.Visible;
                localIcon.Text = "\uE896"; // Download
                localIcon.Margin = new Thickness(4, 0, 0, 0);
                localIcon.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
                localIcon.ToolTip = missingText;
            }
        }
    }

    /// <summary>
    /// Recursively finds a child element by name in the visual tree.
    /// </summary>
    private static T? FindChildByName<T>(DependencyObject parent, string name) where T : FrameworkElement
    {
        int childCount = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < childCount; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);

            if (child is T element && element.Name == name)
                return element;

            var result = FindChildByName<T>(child, name);
            if (result != null)
                return result;
        }
        return null;
    }
}