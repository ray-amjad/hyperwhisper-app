using System.Text;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.ViewModels;

// Settings -> Storage -> Max recording duration, the macOS setting ported to Linux
// (SettingsManager.maxRecordingDurationSeconds, StorageSettingsSection.maxRecordingDurationRow).
// Stored in seconds under the backup's own key, advanced.maxRecordingDuration; 0 is Off.
static class MaxRecordingDurationSettingsTests
{
    private const string Key = "advanced.maxRecordingDuration";

    public static void Run()
    {
        DefaultIsOneHourWhenNothingIsStored();
        PresetsMatchMacOs();
        OffIsZeroAndArmsNothing();
        ValueRoundTripsThroughTheBackupKey();
        LegacyThreeHundredIsUnset();
        NonPresetValueIsListedFirst();
        NullSelectionIsRefused();
        ItemsSwapWriteBackIsRefused();
        HandEditedJunkFallsBackToTheDefault();
        Console.WriteLine("Max recording duration settings tests passed.");
    }

    private static (SettingsViewModel ViewModel, PortableSettingsService Store) Create(Action<PortableSettingsService>? seed = null)
    {
        var files = new InMemoryPrivateFiles();
        var path = Path.Combine(Path.GetTempPath(), "hw-max-duration", "settings.json");
        if (seed is not null)
        {
            var seeding = new PortableSettingsService(files, path);
            Check(seeding.Load().IsSuccess, "seed store did not load");
            seed(seeding);
            Check(seeding.Save().IsSuccess, "seed store did not save");
        }
        var store = new PortableSettingsService(files, path);
        var viewModel = new SettingsViewModel(store);
        viewModel.Load();
        Check(!viewModel.Status.HasError, $"settings did not load: {viewModel.Status.ErrorCode}");
        return (viewModel, store);
    }

    private static void DefaultIsOneHourWhenNothingIsStored()
    {
        Check(SettingsViewModel.DefaultMaxRecordingDurationSeconds == 3600, "the default is not macOS' 3600 seconds");
        Check(SettingsViewModel.MaxRecordingDurationKey == Key, "the setting does not use the backup's key");
        var (viewModel, store) = Create();
        Check(viewModel.MaxRecordingDurationSeconds == 3600, "an empty store did not load one hour");
        Check(viewModel.MaxRecordingDuration == TimeSpan.FromHours(1), "the armed cap is not one hour");
        viewModel.Save();
        Check(store.Get<int>(Key) == 3600, "Save did not write the default in seconds");
    }

    private static void PresetsMatchMacOs()
    {
        Check(SettingsViewModel.MaxRecordingDurationPresets.SequenceEqual([1200, 3600, 7200, 0]),
            "the presets are not 20 min, 1 hour, 2 hours, Off");
        var (viewModel, _) = Create();
        Check(viewModel.MaxRecordingDurationOptions.SequenceEqual(SettingsViewModel.MaxRecordingDurationPresets),
            "a preset value listed an extra option");
    }

    private static void OffIsZeroAndArmsNothing()
    {
        var (viewModel, store) = Create(seed => seed.Set(Key, 0));
        Check(viewModel.MaxRecordingDurationSeconds == 0, "a stored 0 did not load as Off");
        Check(viewModel.MaxRecordingDuration is null, "Off still produced a cap to arm");
        viewModel.MaxRecordingDurationSeconds = -60;
        Check(viewModel.MaxRecordingDurationSeconds == 0 && viewModel.MaxRecordingDuration is null,
            "a negative value was not read as Off");
        viewModel.MaxRecordingDurationChoice = 1200;
        Check(viewModel.MaxRecordingDuration == TimeSpan.FromMinutes(20), "picking 20 minutes did not arm 20 minutes");
        viewModel.MaxRecordingDurationChoice = 0;
        viewModel.Save();
        Check(store.Get<int>(Key) == 0, "Off was not saved as 0");
    }

    private static void ValueRoundTripsThroughTheBackupKey()
    {
        var (viewModel, store) = Create(seed => seed.Set(Key, 7200));
        Check(viewModel.MaxRecordingDurationSeconds == 7200, "two hours did not load");
        viewModel.MaxRecordingDurationChoice = 1200;
        viewModel.Save();
        Check(store.Get<int>(Key) == 1200, "20 minutes was not saved in seconds");
        var reloaded = new SettingsViewModel(store);
        reloaded.Load();
        Check(reloaded.MaxRecordingDurationSeconds == 1200, "20 minutes did not survive a reload");
    }

    // macOS BackupManager+Settings.swift: 300 is the old never-exposed default, not a user choice.
    private static void LegacyThreeHundredIsUnset()
    {
        var (viewModel, store) = Create(seed => seed.Set(Key, 300));
        Check(viewModel.MaxRecordingDurationSeconds == 3600, "the legacy 300 capped recordings at five minutes");
        viewModel.Save();
        Check(store.Get<int>(Key) == 3600, "the legacy 300 was written back");
    }

    private static void NonPresetValueIsListedFirst()
    {
        var (viewModel, _) = Create(seed => seed.Set(Key, 900));
        Check(viewModel.MaxRecordingDurationSeconds == 900, "a non-preset value did not load verbatim");
        Check(viewModel.MaxRecordingDurationOptions.SequenceEqual([900, 1200, 3600, 7200, 0]),
            "a non-preset value was not inserted in front of the presets");
        Check(Equals(viewModel.MaxRecordingDurationChoice, 900), "the picker does not select the non-preset value");

        var changed = new List<string?>();
        viewModel.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        viewModel.MaxRecordingDurationChoice = 3600;
        Check(viewModel.MaxRecordingDurationOptions.SequenceEqual(SettingsViewModel.MaxRecordingDurationPresets),
            "picking a preset did not drop the extra option, as macOS' computed list does");
        Check(changed.Contains(nameof(SettingsViewModel.MaxRecordingDurationOptions))
            && changed.Contains(nameof(SettingsViewModel.MaxRecordingDurationChoice))
            && changed.Contains(nameof(SettingsViewModel.MaxRecordingDuration)),
            "the picker's items, selection or the armed cap were not re-announced");
        changed.Clear();
        viewModel.MaxRecordingDurationChoice = 7200;
        Check(!changed.Contains(nameof(SettingsViewModel.MaxRecordingDurationOptions)),
            "moving between presets rebuilt the picker's items");
    }

    // A ComboBox writes null back while its items are swapped or it leaves the tree (#1967).
    private static void NullSelectionIsRefused()
    {
        var (viewModel, _) = Create(seed => seed.Set(Key, 7200));
        viewModel.MaxRecordingDurationChoice = null;
        viewModel.MaxRecordingDurationChoice = "3600";
        Check(viewModel.MaxRecordingDurationSeconds == 7200, "a null or non-int selection changed the cap");
    }

    // Measured in the real window (MainWindow.Smoke.cs, exit 32): swapping the ComboBox's items makes
    // it write its OLD selection back through the two-way binding, which put 3600 back over a 900
    // that had just been set. The view model refuses writes while the swap is announced.
    private static void ItemsSwapWriteBackIsRefused()
    {
        var (viewModel, _) = Create();
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.MaxRecordingDurationOptions))
            {
                viewModel.MaxRecordingDurationChoice = 3600;   // the old selection, still listed
                viewModel.MaxRecordingDurationChoice = null;
            }
        };
        viewModel.MaxRecordingDurationSeconds = 900;
        Check(viewModel.MaxRecordingDurationSeconds == 900 && viewModel.MaxRecordingDurationOptions[0] == 900,
            "the picker's write-back during its items swap overwrote the new value");
        viewModel.MaxRecordingDurationChoice = 1200;
        Check(viewModel.MaxRecordingDurationSeconds == 1200, "a real pick after the swap was refused");
    }

    private static void HandEditedJunkFallsBackToTheDefault()
    {
        var (viewModel, _) = Create(seed => seed.Set(Key, "sixty"));
        Check(viewModel.MaxRecordingDurationSeconds == 3600, "an unreadable value did not fall back to one hour");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class InMemoryPrivateFiles : IPrivateFileService
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);

        public PlatformResult WriteAllBytesAtomically(string path, ReadOnlySpan<byte> contents)
        {
            _files[path] = contents.ToArray();
            return PlatformResult.Success();
        }

        public PlatformResult WriteAllTextAtomically(string path, string contents)
            => WriteAllBytesAtomically(path, Encoding.UTF8.GetBytes(contents));

        public PlatformResult<byte[]?> ReadAllBytes(string path)
            => PlatformResult<byte[]?>.Success(_files.TryGetValue(path, out var value) ? value.ToArray() : null);

        public PlatformResult<string?> ReadAllText(string path)
            => PlatformResult<string?>.Success(_files.TryGetValue(path, out var value) ? Encoding.UTF8.GetString(value) : null);

        public PlatformResult Delete(string path)
        {
            _files.Remove(path);
            return PlatformResult.Success();
        }

        public PlatformResult<bool> IsRestrictedToCurrentUser(string path)
            => PlatformResult<bool>.Success(_files.ContainsKey(path));
    }
}
