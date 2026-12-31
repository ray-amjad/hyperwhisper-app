using HyperWhisper.Services;
using static HyperWhisper.ModesAndModels.Tests.TestAssert;

namespace HyperWhisper.ModesAndModels.Tests;

internal static class MissingModelSaveRuleTests
{
    internal static void RunAll(Action<string, Action> run)
    {
        run("save: a mode whose own model is missing can still be saved", () =>
            That(!MissingModelSaveRule.BlocksSave("whisper:base", isDownloaded: false, stored: "whisper:base"), "blocked"));

        run("save: a mode cannot be switched to, or created on, a missing model", () =>
        {
            That(MissingModelSaveRule.BlocksSave("whisper:small", isDownloaded: false, stored: "whisper:base"), "switched");
            That(MissingModelSaveRule.BlocksSave("whisper:base", isDownloaded: false, stored: null), "created");
        });

        run("save: a downloaded model never blocks", () =>
            That(!MissingModelSaveRule.BlocksSave("whisper:small", isDownloaded: true, stored: null), "blocked"));
    }
}
