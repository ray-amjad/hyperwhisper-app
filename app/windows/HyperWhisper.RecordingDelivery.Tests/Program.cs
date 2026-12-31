using HyperWhisper.RecordingDelivery.Tests;
using HyperWhisper.SmokeTests;

// Console harness for the recording and delivery rules. Prints PASS/FAIL per check and
// "x/y tests passed"; exits 1 on any failure.

var failures = 0;
var checks = 0;

RecordingDurationLimitChecks.RunAll(Check);
DeliveryRulesTests.RunAll(Check);
KeepAwakeTests.RunAll(Check);
RecordingStartRulesTests.RunAll(Check);
ModeCycleTests.RunAll(Check);
DetectedLanguageTests.RunAll(Check);
PasteTargetRulesTests.RunAll(Check);
ClipboardExtraFormatsTests.RunAll(Check);
OverlayPlacementTests.RunAll(Check);
VirtualDesktopFollowerTests.RunAll(Check);
RecordingFileCheckTests.RunAll(Check);

Console.WriteLine($"{checks - failures}/{checks} tests passed");
return failures == 0 ? 0 : 1;

void Check(string name, Action body)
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
