using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using HyperWhisper.Linux.Localization;
using HyperWhisper.PortableApplication.ViewModels;

namespace HyperWhisper.Linux;

/// <summary>
/// The mode editor as a modal dialog, which is where Windows has always put it. The Modes page
/// keeps only the card grid; the gear on a card and the header's Create Mode both open this.
///
/// The page gives the dialog its own view model. Only a completed write or a missing mode
/// asks the page to reload. Cancel leaves the active mode and its settings alone.
/// </summary>
public partial class ModeEditorWindow : Window
{
    private readonly ModesViewModel? _modes;
    private bool _writing;
    private ModesViewModel.ModeEditorSnapshot? _snapshot;
    private bool _committed;
    private bool _closing;

    public ModeEditorWindow()
    {
        AvaloniaXamlLoader.Load(this);
        Opened += (_, _) => Activate();
        ComboWheelGuard.Attach(this);
    }

    public ModeEditorWindow(ModesViewModel modes) : this(modes, false, null) { }

    public ModeEditorWindow(ModesViewModel modes, bool isCreate, ModesViewModel.ModeEditorSnapshot? snapshot)
        : this()
    {
        _modes = modes ?? throw new ArgumentNullException(nameof(modes));
        _snapshot = snapshot;
        DataContext = modes;
        modes.BeginEditorSession();

        // Windows reassigns the title and the Save label for the create dialog and collapses
        // Delete (ModeEditorWindow.xaml.cs:81-85); Delete hides through IsEditing in the XAML.
        Title = L(isCreate ? "mode.editor.title.create" : "mode.editor.title.edit");
        if (this.FindControl<Button>("ModeSaveButton") is { } save)
            save.Content = L(isCreate ? "modes.button.create" : "modes.button.save");

        modes.PropertyChanged += OnModesPropertyChanged;
        modes.PropertyChanged += OnPickerListChanged;
        AttachModelRows(modes);
        Closed += (_, _) => DetachModes();
    }

    /// <summary>
    /// Re-applies the Model selection after the company row changes the list under it.
    ///
    /// A ComboBox drops a selection its NEW ItemsSource does not hold, and it writes that
    /// null back through the binding. The view model keeps the model and raises the change
    /// again, but that notification arrives while the binding is still writing, so the
    /// binding ignores it and the row stays EMPTY. Measured on the Linux head 2026-09-20:
    /// picking Google over ElevenLabs left the Model row blank with
    /// <c>gemini-3.5-transcribe</c> selected in the view model. Post it instead, so the
    /// re-apply lands after the list change has settled.
    ///
    /// The re-apply writes back through the two-way binding. The view model drops that
    /// echo when the mode chose no model, so the display fallback is never saved.
    /// </summary>
    private void OnModesPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ModesViewModel.CloudTierModels)) return;
        Dispatcher.UIThread.Post(
            () =>
            {
                // Cancel restores the snapshot, which raises CloudTierModels while this
                // handler is still attached. A post queued then runs after the window is
                // gone and must not touch the shared view model.
                if (_modes is null || _closing) return;
                if (this.FindControl<ComboBox>("ModeCloudTierModel") is { } combo)
                    combo.SelectedValue = _modes.CloudTierModel;
            },
            DispatcherPriority.Background);
    }

    private void DetachModes()
    {
        if (_modes is null) return;
        _modes.PropertyChanged -= OnModesPropertyChanged;
        _modes.PropertyChanged -= OnPickerListChanged;
    }

    private static string L(string key) =>
        (Avalonia.Application.Current as App)?.Localization[key] ?? key;

    /// <summary>
    /// Windows marks Cancel IsCancel and Save IsDefault, so Esc discards and Enter saves —
    /// except inside the multi-line boxes, where Enter has to keep inserting a newline.
    /// </summary>
    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelAndClose();
            return;
        }
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None) return;
        if (FocusManager?.GetFocusedElement() is TextBox { AcceptsReturn: true }) return;
        e.Handled = true;
        Save();
    }

    private void OnSave(object? sender, RoutedEventArgs e) => Save();

    private void Save()
    {
        if (_modes is null) { Close(); return; }
        if (_modes.CanSave) Finish(delete: false);
    }

    private async void Finish(bool delete)
    {
        if (_modes is null || _writing || _closing) return;
        _writing = true;
        try
        {
            if (!await TryFinishAsync(_modes, delete)) return;
        }
        finally { _writing = false; }
        _committed = true;
        Close(true);
    }

    internal static async Task<bool> TryFinishAsync(ModesViewModel modes, bool delete)
    {
        if (delete) await modes.DeleteAsync();
        else await modes.SaveAsync();
        // A missing row is terminal. A second Save would edit the fallback selected by the reload.
        return !modes.Status.HasError || modes.Status.ErrorCode == "modes.not_found";
    }

    /// <summary>
    /// Windows confirms a delete with a YesNo MessageBox, and refuses outright when this is the
    /// last mode (ModeEditorWindow.xaml.cs:2279-2303). Both wordings come from the same catalog
    /// keys, so the two apps read identically by construction.
    /// </summary>
    private async void OnDelete(object? sender, RoutedEventArgs e)
    {
        if (_modes is null) { Close(); return; }
        if (_writing) return;
        if (_modes.Items.Count <= 1)
        {
            await ConfirmWindow.ShowNoticeAsync(this,
                L("mode.editor.delete.cannotDelete.title"),
                L("mode.editor.delete.cannotDelete.message"));
            return;
        }
        var confirmed = await ConfirmWindow.ShowAsync(this,
            L("mode.editor.delete.confirm.title"),
            LF("mode.editor.delete.confirm.message", _modes.Selected?.Name ?? _modes.Name));
        if (confirmed) Finish(delete: true);
    }

    private static string LF(string key, params object[] args) =>
        (Avalonia.Application.Current as App)?.Localization.Format(key, args) ?? key;

    private void OnCancel(object? sender, RoutedEventArgs e) => CancelAndClose();

    /// <summary>
    /// The provider whose "Manage in Library" link closed the dialog, else null. MainWindow opens
    /// the key manager for it once the dialog is gone, as macOS dismisses the sheet first.
    /// </summary>
    public string? ManageKeysProvider { get; private set; }

    private void OnManageKeys(object? sender, RoutedEventArgs e)
    {
        ManageKeysProvider = (sender as Control)?.DataContext as string;
        CancelAndClose();
    }

    private void OnClearUserPrompt(object? sender, RoutedEventArgs e)
    {
        if (_modes is not null) _modes.UserSystemPrompt = string.Empty;
    }

    private void CancelAndClose()
    {
        if (_writing) return;
        _closing = true;
        DetachModes();
        Discard();
        Close();
    }

    /// <summary>
    /// Restores the pre-dialog state. Also runs when the window is closed from the title bar,
    /// which on Windows is the same Cancel path.
    /// </summary>
    private void Discard()
    {
        // Every close comes through here, a saved one too, and before the restore below changes
        // the providers the notices follow.
        _modes?.StopKeyNotices();
        if (_committed || _modes is null) return;
        _committed = true;
        _modes.EndEditorSession();
        if (_snapshot is { } state) _modes.RestoreEditorState(state);
        else _modes.ReloadSelected();
        _snapshot = null;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (_writing) { e.Cancel = true; return; }
        // Detach BEFORE Discard: the restore it runs raises the change this handler reacts to.
        _closing = true;
        DetachModes();
        Discard();
        base.OnClosing(e);
    }
}
