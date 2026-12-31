using HyperWhisper.Services;
using static HyperWhisper.RecordingDelivery.Tests.TestAssert;

namespace HyperWhisper.RecordingDelivery.Tests;

internal static class ModeCycleTests
{
    private static readonly string[] Modes = ["cloud a", "local a", "cloud b", "local b"];

    internal static void RunAll(Action<string, Action> run)
    {
        run("mode shortcut: online it goes through every mode and starts again", () =>
        {
            Equal("local a", Next("cloud a", online: true), "after cloud a");
            Equal("cloud a", Next("local b", online: true), "after the last mode");
            Equal("cloud a", Next("deleted", online: true), "after a deleted mode");
        });

        run("mode shortcut: offline it stops only at modes that work without a network", () =>
        {
            Equal("local b", Next("local a", online: false), "after local a");
            Equal("local a", Next("local b", online: false), "after local b");
            Equal("local a", Next("cloud b", online: false), "after a cloud mode");
            That(!ModeCycle.TryNext<string>(["cloud a"], _ => false, _ => true, out _), "a mode was picked when none works");
        });
    }

    private static string Next(string current, bool online)
    {
        That(ModeCycle.TryNext(Modes, mode => online || mode.StartsWith("local"), mode => mode == current, out var next), "no mode was picked");
        return next;
    }
}
