using HyperWhisper.AppShell.Tests;

// Rules behind the Windows tray, the main window and Home. Prints PASS/FAIL per check and
// "x/y tests passed"; exits 1 on any failure.

var failures = 0;
var checks = 0;

void Run(string name, Action body)
{
    checks++;
    try
    {
        body();
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception ex)
    {
        failures++;
        Console.WriteLine($"FAIL {name}: {ex.Message}");
    }
}

TrayActivityTests.RunAll(Run);
MissingKeyNoticeTests.RunAll(Run);
MainWindowTests.RunAll(Run);
LastPageTests.RunAll(Run);
SmallWindowNamesTests.RunAll(Run);
TextDirectionTests.RunAll(Run);
StatusBarTests.RunAll(Run);
HomeStatsTests.RunAll(Run);
AutoDeletePlanTests.RunAll(Run);
OldRecordingsTests.RunAll(Run);
CountdownTests.RunAll(Run);

Console.WriteLine($"{checks - failures}/{checks} tests passed");
return failures == 0 ? 0 : 1;
