using HyperWhisper.Services;
using static HyperWhisper.ModesAndModels.Tests.TestAssert;

namespace HyperWhisper.ModesAndModels.Tests;

internal static class LocalTextModelPreloadTests
{
    internal static void RunAll(Action<string, Action> run)
    {
        run("clean-up model: it loads when its mode is selected, once", () =>
        {
            Equal(LocalTextModelStep.Load, Next(@"C:\m\a.gguf", null), "nothing loaded");
            Equal(LocalTextModelStep.Load, Next(@"C:\m\a.gguf", @"C:\m\b.gguf"), "another model loaded");
            Equal(LocalTextModelStep.Nothing, Next(@"C:\m\a.gguf", @"c:\M\a.gguf"), "already loaded");
        });

        run("clean-up model: it leaves memory when the selected mode does not use it", () =>
        {
            Equal(LocalTextModelStep.Unload, Next(null, @"C:\m\a.gguf"), "loaded");
            Equal(LocalTextModelStep.Unload, Next(null, @"C:\m\a.gguf", lowMemory: true), "loaded, low memory");
            Equal(LocalTextModelStep.Nothing, Next(null, null), "not loaded");
        });

        run("clean-up model: a dictation under way keeps its model", () =>
        {
            Equal(LocalTextModelStep.Nothing, Next(null, @"C:\m\a.gguf", needed: true), "unload");
            Equal(LocalTextModelStep.Nothing, Next(@"C:\m\b.gguf", @"C:\m\a.gguf", needed: true), "swap");
        });

        run("clean-up model: it is not loaded early when memory is short", () =>
            Equal(LocalTextModelStep.Nothing, Next(@"C:\m\a.gguf", null, lowMemory: true), "low memory"));
    }

    private static LocalTextModelStep Next(
        string? wanted, string? loaded, bool needed = false, bool lowMemory = false) =>
        LocalTextModelPreload.Next(wanted, loaded, needed, lowMemory);
}
