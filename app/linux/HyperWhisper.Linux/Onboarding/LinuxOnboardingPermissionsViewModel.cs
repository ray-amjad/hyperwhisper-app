using System.Windows.Input;
using HyperWhisper.Linux.Platform.Input;
using HyperWhisper.PortableApplication.ViewModels;

namespace HyperWhisper.Linux;

/// <summary>What the desktop allows now.</summary>
/// <param name="GlobalShortcuts">The shortcut backend can listen.</param>
/// <param name="MissingInputStep">The <see cref="EvdevErrorCodes"/> permission code of the step that
/// gives the user their keyboard and paste devices, or null when nothing needs it.</param>
internal sealed record LinuxOnboardingCapabilities(
    bool AudioCapture,
    bool Clipboard,
    bool UInput,
    bool GlobalShortcuts,
    string? MissingInputStep = null);

/// <summary>The app around the permissions step. A null action hides its button.</summary>
internal sealed record LinuxOnboardingPermissionActions(
    Func<LinuxOnboardingCapabilities> Check,
    Func<string, Task<bool>> Copy,
    Action? OpenSoundSettings = null);

/// <summary>
/// The permissions step: microphone, shortcut and text delivery, each with its state and a way to
/// fix it. Linux grants nothing from a dialog, so the fix is a command the user runs; it is shown
/// and copied, never run by the app.
/// </summary>
internal sealed class LinuxOnboardingPermissionsViewModel : ViewModelBase
{
    private readonly LinuxOnboardingPermissionActions _actions;
    private readonly Func<string, string> _text;
    private bool _copied;

    public LinuxOnboardingPermissionsViewModel(
        LinuxOnboardingCapabilities capabilities,
        LinuxOnboardingPermissionActions actions,
        string shortcut,
        Func<string, string> text)
    {
        Capabilities = capabilities;
        _actions = actions;
        _text = text;
        Shortcut = shortcut;
        OpenSoundSettingsCommand = new AsyncCommand(_ => { _actions.OpenSoundSettings?.Invoke(); return Task.CompletedTask; });
        CopyFixCommand = new AsyncCommand(_ => CopyFixAsync());
        CheckAgainCommand = new AsyncCommand(_ => { CheckAgain(); return Task.CompletedTask; });
    }

    public event EventHandler? Changed;

    public LinuxOnboardingCapabilities Capabilities { get; private set; }
    public bool IsMicrophoneReady => Capabilities.AudioCapture;
    public bool IsMicrophoneBlocked => !IsMicrophoneReady;
    public bool CanOpenSoundSettings => _actions.OpenSoundSettings is not null;
    public bool ShowsSoundSettings => IsMicrophoneBlocked && CanOpenSoundSettings;

    /// <summary>The recording shortcut as the app writes it everywhere else.</summary>
    public string Shortcut { get; }
    public bool IsShortcutReady => Capabilities.GlobalShortcuts;
    public string ShortcutState => _text(IsShortcutReady
        ? "onboarding.permissions.shortcut.registered" : "onboarding.permissions.shortcut.conflict");

    /// <summary>A paste goes through the clipboard, so without its helper the text cannot leave the app.</summary>
    public bool IsPasteReady => Capabilities.Clipboard && Capabilities.UInput;
    public bool IsClipboardOnly => Capabilities.Clipboard && !Capabilities.UInput;
    public string DeliveryState => _text(IsPasteReady ? "onboarding.done.textDelivery.cursor"
        : IsClipboardOnly ? "onboarding.done.textDelivery.clipboard" : "linux.uiStatus.clipboard.copy_failed");

    private string? FixKey => Capabilities.MissingInputStep is { } step ? LinuxShortcutStartMessages.MessageKey(step) : null;
    public bool HasFix => FixKey is not null;
    public string? FixText => FixKey is { } key ? _text(key) : null;

    /// <summary>The command that <see cref="FixText"/> names, alone, so it can be read and copied whole.</summary>
    public string? FixCommand => Capabilities.MissingInputStep switch
    {
        EvdevErrorCodes.PermissionDenied => "sudo usermod -aG hyperwhisper-input $USER",
        EvdevErrorCodes.PermissionRules => "sudo udevadm control --reload-rules && sudo udevadm trigger --subsystem-match=input"
            + " && sudo udevadm trigger --subsystem-match=misc --sysname-match=uinput",
        _ => null,
    };
    public bool HasFixCommand => FixCommand is not null;
    public bool IsCopied { get => _copied; private set => Set(ref _copied, value); }

    /// <summary>Nothing is missing, so there is nothing to check again.</summary>
    public bool AllReady => IsMicrophoneReady && IsShortcutReady && IsPasteReady;

    public ICommand OpenSoundSettingsCommand { get; }
    public ICommand CopyFixCommand { get; }
    public ICommand CheckAgainCommand { get; }

    public async Task CopyFixAsync()
    {
        if (FixCommand is { } command) IsCopied = await _actions.Copy(command);
    }

    /// <summary>Asks the desktop again. The window also does this when the user comes back to it.</summary>
    public void CheckAgain()
    {
        var now = _actions.Check();
        if (now == Capabilities) return;
        Capabilities = now;
        IsCopied = false;
        foreach (var name in (string[])[nameof(IsMicrophoneReady), nameof(IsMicrophoneBlocked), nameof(ShowsSoundSettings),
            nameof(IsShortcutReady), nameof(ShortcutState), nameof(IsPasteReady), nameof(IsClipboardOnly), nameof(DeliveryState),
            nameof(HasFix), nameof(FixText), nameof(FixCommand), nameof(HasFixCommand), nameof(AllReady)])
            Notify(name);
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
