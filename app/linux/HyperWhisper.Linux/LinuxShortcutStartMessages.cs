using HyperWhisper.Linux.Platform.Input;
using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux;

/// <summary>
/// The Home warning banner and the platform status line show the error of a shortcut start that
/// failed. For the three keyboard-permission codes that text is a catalogued fix the user can follow;
/// every other code keeps the platform message it carries today. Kept free of Avalonia types so a
/// test can pick the text without a window.
/// </summary>
internal static class LinuxShortcutStartMessages
{
    internal static string? MessageKey(string code) => code switch
    {
        EvdevErrorCodes.PermissionDenied => "linux.shortcuts.permission.join",
        EvdevErrorCodes.PermissionRelogin => "linux.shortcuts.permission.relogin",
        EvdevErrorCodes.PermissionRules => "linux.shortcuts.permission.rules",
        _ => null,
    };

    internal static string Describe(PlatformError error, Func<string, string> localize)
    {
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(localize);
        return MessageKey(error.Code) is { } key ? localize(key) : error.Message;
    }
}
