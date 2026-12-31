using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.PortableApplication.ViewModels;

namespace HyperWhisper.Linux;

/// <summary>
/// The tray's Microphone submenu as a mirror of the shell's one microphone choice
/// (<see cref="MicrophonePickerViewModel"/>, which Home and Settings → Sound bind): the same
/// rows, the same localized labels, and a pick that goes through the same setter.
/// </summary>
internal static class LinuxTrayMicrophones
{
    internal static TrayMicrophoneMenu? CreateMenu(MicrophonePickerViewModel picker, bool enabled) =>
        TrayMicrophoneMenu.Create(
            picker.Choices.Select(Row), picker.SelectedChoice is { } selected ? Row(selected) : null, enabled);

    /// <summary>Picks the clicked row. It is looked up again, because the device can be unplugged
    /// between the publish and the click; false refuses the pick. The "Default" row carries no
    /// device, so it still matches after the automatic pick, and with it the label, has changed.</summary>
    internal static bool TryPick(MicrophonePickerViewModel picker, TrayMicrophoneRow row)
    {
        if (row.Kind == TrayMicrophoneRowKind.NotConnected) return false;
        var choice = picker.Choices.FirstOrDefault(item => Kind(item.Kind) == row.Kind
            && string.Equals(item.DeviceId, row.DeviceId, StringComparison.Ordinal)
            && string.Equals(item.DeviceName, row.DeviceName, StringComparison.Ordinal));
        if (choice is null) return false;
        // The setter ignores the row that is already checked.
        picker.SelectedChoice = choice;
        return true;
    }

    private static TrayMicrophoneRow Row(MicrophoneChoice choice) =>
        new(Kind(choice.Kind), choice.DeviceId, choice.DeviceName, choice.Label);

    private static TrayMicrophoneRowKind Kind(MicrophoneChoiceKind kind) => kind switch
    {
        MicrophoneChoiceKind.SystemDefault => TrayMicrophoneRowKind.Default,
        MicrophoneChoiceKind.Disconnected => TrayMicrophoneRowKind.NotConnected,
        _ => TrayMicrophoneRowKind.Device,
    };
}
