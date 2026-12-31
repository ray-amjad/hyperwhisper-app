using System.Text.Json.Nodes;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.ViewModels;
using HyperWhisper.Storage;

/// <summary>Deleting old recordings after minutes, hours or days (macOS AutoDeleteSettingsManager).</summary>
internal static class AutoDeleteUnitTests
{
    public static async Task RunAsync(PortableSettingsService settings, ApplicationBackupService backup)
    {
        var before = settings.Snapshot();
        SettingsViewModel Load() { var model = new SettingsViewModel(settings); model.Load(); return model; }
        void Store(string unit, object? value)
        {
            settings.Set("autoDeleteDaysOld", 14);
            settings.Set("autoDeleteTimeUnit", unit);
            settings.Set("autoDeleteValue", value);
            settings.Save();
        }

        // A profile from before the unit counts in days.
        settings.Set("autoDeleteDaysOld", 14);
        settings.Remove("autoDeleteTimeUnit");
        settings.Remove("autoDeleteValue");
        settings.Save();
        var model = Load();
        Check(model is { AutoDeleteUnit: StorageRetentionUnit.Days, AutoDeleteValue: 14, AutoDeleteDaysOld: 14, AutoDeleteUnitIndex: 2 }, "days are not the first choice");

        // The number stays when the unit changes, and the days keep their own number.
        model.AutoDeleteUnitIndex = 0;
        Check(model is { AutoDeleteUnit: StorageRetentionUnit.Minutes, AutoDeleteValue: 14 }, "minutes did not take the number over");
        model.AutoDeleteValue = 600_000;
        Check(model.AutoDeleteValue == 525_600, "more than a year of minutes");
        model.AutoDeleteUnitIndex = 1;
        Check(model is { AutoDeleteUnit: StorageRetentionUnit.Hours, AutoDeleteValue: 8760, AutoDeleteDaysOld: 14 }, "hours did not cut the number, or changed the days");
        model.AutoDeleteUnitIndex = -1;
        Check(model.AutoDeleteUnit == StorageRetentionUnit.Hours, "a list that was taken down chose a unit");
        model.AutoDeleteValue = 0;
        Check(model.AutoDeleteValue == 1, "nothing was accepted as an age");
        model.AutoDeleteValue = 36;
        model.SaveCommand.Execute(null);
        Check(settings.Get<string>("autoDeleteTimeUnit") == "hours" && settings.Get<int>("autoDeleteValue") == 36
            && settings.Get<int>("autoDeleteDaysOld") == 14, "the unit was not saved");
        Check(Load() is { AutoDeleteUnit: StorageRetentionUnit.Hours, AutoDeleteValue: 36, AutoDeleteDaysOld: 14 }, "the unit was not read again");

        // A file that cannot be read right must never mean minutes.
        foreach (var (unit, value) in new (string, object?)[] { ("minutes", 0), ("minutes", "many"), ("weeks", 2), ("minutes", null) })
        {
            Store(unit, value);
            Check(Load() is { AutoDeleteUnit: StorageRetentionUnit.Days, AutoDeleteValue: 14 }, $"{unit} and {value ?? "nothing"} do not mean days");
        }

        // A backup carries the unit. One from before it carries days, whatever is set here.
        Store("minutes", 45);
        var exported = JsonNode.Parse(await backup.ExportAsync())!;
        var slice = exported["platformExtensions"]!["linux"]!["settings"]!.AsObject();
        Check(slice["autoDeleteTimeUnit"]?.GetValue<string>() == "minutes" && slice["autoDeleteValue"]?.GetValue<int>() == 45, "the backup leaves the unit out");
        Store("hours", 3);
        Check((await backup.ImportAsync(exported.ToJsonString())).IsSuccess && Load() is { AutoDeleteUnit: StorageRetentionUnit.Minutes, AutoDeleteValue: 45 },
            "the backup did not bring the unit back");
        slice.Remove("autoDeleteTimeUnit");
        slice.Remove("autoDeleteValue");
        slice["autoDeleteDaysOld"] = 60;
        Check((await backup.ImportAsync(exported.ToJsonString())).IsSuccess && Load() is { AutoDeleteUnit: StorageRetentionUnit.Days, AutoDeleteValue: 60 },
            "the days of an older backup were read as minutes");
        settings.Replace(before);
        Check(settings.Save().IsSuccess, "the settings of the other tests were not put back");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
