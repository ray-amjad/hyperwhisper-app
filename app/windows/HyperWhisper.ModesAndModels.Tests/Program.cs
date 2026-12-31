using HyperWhisper.ModesAndModels.Tests;

// Console harness for the rules of modes and models. Prints PASS/FAIL per check and
// "x/y tests passed"; exits 1 on any failure.

var failures = 0;
var checks = 0;

NewModeDefaultsTests.RunAll(Check);
LocalTextModelPreloadTests.RunAll(Check);
ApiKeyTestTests.RunAll(Check);
StoredKeyStatusTests.RunAll(Check);
CloudAudioFormatRecoveryTests.RunAll(Check);
RestoredModeModelsTests.RunAll(Check);
CleanUpProviderNotesTests.RunAll(Check);
MissingModelSaveRuleTests.RunAll(Check);
PresetLabelTests.RunAll(Check);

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
