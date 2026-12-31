using HyperWhisper.Linux;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.Linux.Platform.Files;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.PortableApplication.ViewModels;

// The tray's Microphone submenu against the real shell picker: the rows, the check and the
// labels are the picker's, and a pick lands in the same saved setting Home and Settings use.
static class LinuxTrayMicrophonesTests
{
    private static readonly AudioInputDevice BuiltIn = new("built-in", "Built-in Audio", IsDefault: true);
    private static readonly AudioInputDevice Cable = new("cable", "VB-Cable Virtual Source");
    private static readonly AudioInputDevice Left = new("usb-1", "USB Mic");
    private static readonly AudioInputDevice Right = new("usb-2", "USB Mic");

    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "hw-tray-mics-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new StaticPaths(root);
            var database = new ApplicationDb(paths);
            await database.MigrateAsync();
            var settings = new PortableSettingsService(new LinuxPrivateFileService(), paths);
            Check(settings.Load().IsSuccess, "the settings file did not load");
            var devices = new SwappableDevices { Available = [BuiltIn, Cable, Left, Right] };
            using var workflow = new TranscriptionWorkflow(new StatusTestRecorder(root), devices, new StatusTestTranscriber(),
                new HistoryRepository(database, paths));
            using var shell = new ApplicationShellViewModel(database, settings, workflow, paths: paths);
            var picker = shell.Microphone!;
            workflow.RefreshDevices();

            string Shown()
            {
                var menu = LinuxTrayMicrophones.CreateMenu(picker, enabled: true)!;
                return string.Join("|", menu.Rows.Select((row, index) => (index == menu.ActiveIndex ? "*" : "") + row.Label));
            }
            TrayMicrophoneRow Row(string? id) =>
                LinuxTrayMicrophones.CreateMenu(picker, enabled: true)!.Rows.Single(row => row.DeviceId == id);
            string? Recorded() => shell.Recording!.SelectedAudioDevice?.Id;

            Check(Shown() == "*Default \u00b7 Built-in Audio|Built-in Audio|VB-Cable Virtual Source|USB Mic|USB Mic", Shown());

            // The second of two same-named devices: that one is checked and records.
            var left = Row(Left.Id);
            Check(LinuxTrayMicrophones.TryPick(picker, Row(Right.Id)), "a connected device was refused");
            Check(Shown() == "Default \u00b7 Built-in Audio|Built-in Audio|VB-Cable Virtual Source|USB Mic|*USB Mic", Shown());
            Check(Recorded() == Right.Id && picker.SavedDeviceName == Right.Name, "the clicked same-named device was not picked");
            // Clicking the checked row changes nothing.
            Check(LinuxTrayMicrophones.TryPick(picker, Row(Right.Id)) && Recorded() == Right.Id, "re-clicking the checked row changed the pick");
            Check(LinuxTrayMicrophones.TryPick(picker, left) && Recorded() == Left.Id, "the other same-named device was not picked");

            // Both unplugged: the choice stays, right under Default, and cannot be clicked; a click
            // that was on its way to a device that is gone is refused.
            devices.Available = [Cable with { IsDefault = true }, BuiltIn with { IsDefault = false }];
            workflow.RefreshDevices();
            Check(Shown() == "Default \u00b7 Built-in Audio|*USB Mic (not connected)|VB-Cable Virtual Source|Built-in Audio", Shown());
            var missing = LinuxTrayMicrophones.CreateMenu(picker, enabled: true)!.Rows[1];
            Check(!LinuxTrayMicrophones.TryPick(picker, missing) && !LinuxTrayMicrophones.TryPick(picker, left)
                && picker.SavedDeviceName == Left.Name, "an unplugged device was picked");

            // Default still picks after its label moved on; it clears the saved choice.
            Check(LinuxTrayMicrophones.TryPick(picker, new(TrayMicrophoneRowKind.Default, null, null, "Default \u00b7 old")),
                "Default was refused after the automatic pick changed");
            Check(picker.SavedDeviceName is null && Recorded() == BuiltIn.Id, "Default did not clear the saved choice");
            Check(Shown() == "*Default \u00b7 Built-in Audio|VB-Cable Virtual Source|Built-in Audio", Shown());

            // A pick made elsewhere is what the next menu checks; a virtual device picked by hand stays.
            picker.SelectedChoice = picker.Choices.Single(choice => choice.DeviceId == Cable.Id);
            Check(Shown() == "Default \u00b7 Built-in Audio|*VB-Cable Virtual Source|Built-in Audio", Shown());
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Tray microphones: " + message);
    }

    private sealed class SwappableDevices : IAudioInputDeviceService
    {
        public event EventHandler? DevicesChanged { add { } remove { } }
        public IReadOnlyList<AudioInputDevice> Available { get; set; } = [];
        public PlatformResult<IReadOnlyList<AudioInputDevice>> GetAvailableDevices() =>
            PlatformResult<IReadOnlyList<AudioInputDevice>>.Success(Available);
        public void Dispose() { }
    }
}
