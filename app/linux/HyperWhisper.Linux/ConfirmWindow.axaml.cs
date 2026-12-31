using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;

namespace HyperWhisper.Linux;

/// <summary>
/// The Linux stand-in for the native Windows MessageBox. Windows guards every destructive action
/// behind one (delete a mode, delete a model, delete recordings, clear stored audio, deactivate a
/// licence); Linux used to act on the first click. Callers pass the Windows catalog KEY, not the
/// English text, so the two apps cannot drift apart in wording.
/// </summary>
public partial class ConfirmWindow : Window
{
    private bool _result;
    private bool _enterConfirms = true;

    public ConfirmWindow()
    {
        AvaloniaXamlLoader.Load(this);
        Opened += (_, _) => Activate();
        // Set here, not in the XAML: the localization test matches (Title|Text|Content|...)="…"
        // lexically, so a literal SizeToContent="Height" reads to it as Content="Height".
        SizeToContent = SizeToContent.Height;
    }

    /// <summary>A YesNo prompt. Returns true when the user chose Yes.</summary>
    public static Task<bool> ShowAsync(Window owner, string title, string message)
        => ShowAsync(owner, title, message, notice: false);

    /// <summary>An OK-only notice, the Windows MessageBoxButton.OK + Information shape.</summary>
    public static async Task ShowNoticeAsync(Window owner, string title, string message)
        => await ShowAsync(owner, title, message, notice: true);

    /// <summary>
    /// Asks whether a new file replaces the one that is transcribed. As on macOS and Windows, Enter,
    /// Escape and closing the window all keep the running one: only the other button cancels it.
    /// </summary>
    internal static async Task<bool> ShowReplaceFileJobAsync(Window owner, Localization.AvaloniaLocalizationBridge text)
    {
        var window = new ConfirmWindow { Title = text.GetRequired("transcribe.file.busy.title"), _enterConfirms = false };
        window.FindControl<TextBlock>("ConfirmMessage")!.Text = text.GetRequired("transcribe.file.busy.message");
        var replace = window.FindControl<Button>("ConfirmYesButton")!;
        var keep = window.FindControl<Button>("ConfirmNoButton")!;
        replace.Content = text.GetRequired("transcribe.file.busy.cancelAndStart");
        keep.Content = text.GetRequired("transcribe.file.busy.keepRunning");
        replace.Classes.Remove("accent");
        keep.Classes.Add("accent");
        window.Opened += (_, _) => keep.Focus();
        await window.ShowDialog(owner);
        return window._result;
    }

    /// <summary>A prompt whose two buttons say what they do. Returns true for <paramref name="accept"/>.</summary>
    public static Task<bool> ShowAsync(Window owner, string title, string message, string accept, string decline)
        => ShowAsync(owner, title, message, notice: false, accept, decline);

    private static async Task<bool> ShowAsync(Window owner, string title, string message, bool notice,
        string? accept = null, string? decline = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var window = new ConfirmWindow { Title = title };
        if (window.FindControl<TextBlock>("ConfirmMessage") is { } body) body.Text = message;
        if (accept is not null && window.FindControl<Button>("ConfirmYesButton") is { } acceptButton) acceptButton.Content = accept;
        if (decline is not null && window.FindControl<Button>("ConfirmNoButton") is { } declineButton) declineButton.Content = decline;
        if (notice)
        {
            // OK + Information: one button, and it reads OK rather than Yes.
            if (window.FindControl<Button>("ConfirmNoButton") is { } no) no.IsVisible = false;
            if (window.FindControl<Button>("ConfirmYesButton") is { } yes)
                yes.Content = (Avalonia.Application.Current as App)?.Localization["common.ok"] ?? "OK";
        }
        await window.ShowDialog(owner);
        return window._result;
    }

    private void OnYes(object? sender, RoutedEventArgs e)
    {
        _result = true;
        Close();
    }

    private void OnNo(object? sender, RoutedEventArgs e) => Close();

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        // Esc is No and Enter is Yes, the MessageBox defaults.
        if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        else if (e.Key == Key.Enter && _enterConfirms) { e.Handled = true; _result = true; Close(); }
    }
}
