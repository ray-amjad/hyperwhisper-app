using HyperWhisper.Services;
using static HyperWhisper.ModesAndModels.Tests.TestAssert;

namespace HyperWhisper.ModesAndModels.Tests;

internal static class RestoredModeModelsTests
{
    private static readonly HashSet<string> Downloadable = ["whisper-base", "local-llm-gemma"];

    internal static void RunAll(Action<string, Action> run)
    {
        run("restore: each missing model is offered once, and each mode that lacks one is counted", () =>
        {
            var missing = RestoredModeModels.Missing(
                [["whisper-base"], ["whisper-base", "local-llm-gemma"], ["parakeet-v3"], []], Downloadable);
            Equal("whisper-base, local-llm-gemma", string.Join(", ", missing.ModelIds), "models");
            Equal(2, missing.ModeCount, "modes");
        });

        run("restore: nothing is offered when every model is here, or does not run on this PC", () =>
        {
            var missing = RestoredModeModels.Missing([["parakeet-v3"], []], Downloadable);
            Equal(0, missing.ModelIds.Count, "models");
            Equal(0, missing.ModeCount, "modes");
        });
    }
}
