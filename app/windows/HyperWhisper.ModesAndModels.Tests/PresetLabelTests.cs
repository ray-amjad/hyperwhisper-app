using HyperWhisper.Services;
using static HyperWhisper.ModesAndModels.Tests.TestAssert;

namespace HyperWhisper.ModesAndModels.Tests;

internal static class PresetLabelTests
{
    internal static void RunAll(Action<string, Action> run)
    {
        run("mode card: each preset has its own name", () =>
        {
            foreach (var preset in new[] { "message", "mail", "note", "meeting", "code", "custom" })
                Equal($"mode.editor.preset.{preset}", PresetLabel.KeyFor(preset), preset);
        });

        run("mode card: no preset, an old one and an unknown one show the Hyper they run as", () =>
        {
            foreach (var preset in new[] { "hyper", "voiceToText", "", null, "newer-than-this-app" })
                Equal("modes.preset.hyper.name", PresetLabel.KeyFor(preset), preset ?? "null");
        });
    }
}
