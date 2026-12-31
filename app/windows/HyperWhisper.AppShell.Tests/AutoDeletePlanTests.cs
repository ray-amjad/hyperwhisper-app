using HyperWhisper.Services.AppShell;
using HyperWhisper.SharedCore;
using static HyperWhisper.AppShell.Tests.TestAssert;

namespace HyperWhisper.AppShell.Tests;

internal static class AutoDeletePlanTests
{
    public static void RunAll(Action<string, Action> run)
    {
        run("the unit survives the settings file, and anything unknown means days", () =>
        {
            foreach (var unit in Enum.GetValues<PortableRetentionUnit>())
                Equal(unit, AutoDeletePlan.UnitFrom(AutoDeletePlan.Stored(unit)), unit.ToString());
            // The safe answer: "seconds" from a later version must not become minutes.
            foreach (var stored in new[] { null, "", "Minutes", "seconds" })
                Equal(PortableRetentionUnit.Days, AutoDeletePlan.UnitFrom(stored), $"'{stored}'");
        });

        run("a value stays between one unit and a year", () =>
        {
            Equal(1, AutoDeletePlan.Clamp(PortableRetentionUnit.Minutes, 0), "0 minutes");
            Equal(90, AutoDeletePlan.Clamp(PortableRetentionUnit.Minutes, 90), "90 minutes");
            Equal(525_600, AutoDeletePlan.Clamp(PortableRetentionUnit.Minutes, int.MaxValue), "most minutes");
            Equal(8_760, AutoDeletePlan.Clamp(PortableRetentionUnit.Hours, 1_000_000), "most hours");
            Equal(365, AutoDeletePlan.Clamp(PortableRetentionUnit.Days, 1_000), "most days");
        });

        run("whole days are never shorter than the time the user asked for", () =>
        {
            Equal(1, AutoDeletePlan.WholeDays(PortableRetentionUnit.Minutes, 5), "5 minutes");
            Equal(1, AutoDeletePlan.WholeDays(PortableRetentionUnit.Hours, 24), "24 hours");
            Equal(2, AutoDeletePlan.WholeDays(PortableRetentionUnit.Hours, 25), "25 hours");
            Equal(365, AutoDeletePlan.WholeDays(PortableRetentionUnit.Minutes, int.MaxValue), "a year of minutes");
            Equal(30, AutoDeletePlan.WholeDays(PortableRetentionUnit.Days, 30), "30 days");
        });

        run("a backup gives the time back in its own unit, and an older one in days", () =>
        {
            Equal((PortableRetentionUnit.Minutes, 30), AutoDeletePlan.FromBackup(1, "minutes", 30), "30 minutes");
            Equal((PortableRetentionUnit.Hours, 30), AutoDeletePlan.FromBackup(2, "hours", 30), "30 hours");
            Equal((PortableRetentionUnit.Days, 14), AutoDeletePlan.FromBackup(14, null, null), "14 days");
            // Half a pair, or a unit from a later version, must not turn into a short time.
            Equal((PortableRetentionUnit.Days, 2), AutoDeletePlan.FromBackup(2, "hours", null), "no value");
            Equal((PortableRetentionUnit.Days, 2), AutoDeletePlan.FromBackup(2, "seconds", 5), "unknown unit");
            Equal(null, AutoDeletePlan.FromBackup(null, null, null), "nothing");
        });

        run("the app looks every minute for minutes, every 5 for hours and every hour for days", () =>
        {
            Equal(TimeSpan.FromMinutes(1), AutoDeletePlan.Interval(PortableRetentionUnit.Minutes), "minutes");
            Equal(TimeSpan.FromMinutes(5), AutoDeletePlan.Interval(PortableRetentionUnit.Hours), "hours");
            Equal(TimeSpan.FromHours(1), AutoDeletePlan.Interval(PortableRetentionUnit.Days), "days");
        });
    }
}
