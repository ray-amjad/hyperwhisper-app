using HyperWhisper.SmokeTests;

// Prints PASS/FAIL per check and "x/y tests passed"; exits 1 on any failure.

var checks = 0;
var failures = 0;

MicrophoneRemovalChecks.RunAll((name, body) =>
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
});

Console.WriteLine($"{checks - failures}/{checks} tests passed");
return failures == 0 ? 0 : 1;
