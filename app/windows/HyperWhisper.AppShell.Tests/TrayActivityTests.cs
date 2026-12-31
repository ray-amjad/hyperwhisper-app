using System.Xml.Linq;
using HyperWhisper.Services.AppShell;
using static HyperWhisper.AppShell.Tests.TestAssert;

namespace HyperWhisper.AppShell.Tests;

internal static class TrayActivityTests
{
    public static void RunAll(Action<string, Action> run)
    {
        run("the tray says recording first, then processing, then nothing", () =>
        {
            Equal(TrayActivity.Recording, TrayActivityRules.Current(true, false), "recording");
            Equal(TrayActivity.Recording, TrayActivityRules.Current(true, true), "recording beside a transcription");
            Equal(TrayActivity.Processing, TrayActivityRules.Current(false, true), "transcribing");
            Equal(TrayActivity.Idle, TrayActivityRules.Current(false, false), "idle");
        });

        run("each busy state has its own text and idle has none", () =>
        {
            var known = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Strings.resx"))
                .Descendants("data").Select(d => (string)d.Attribute("name")!).ToHashSet();
            var recording = TrayActivityRules.TextKey(TrayActivity.Recording);
            var processing = TrayActivityRules.TextKey(TrayActivity.Processing);
            True(recording != null && known.Contains(recording), $"no text for {recording}");
            True(processing != null && known.Contains(processing), $"no text for {processing}");
            True(recording != processing, "both states have the same text");
            Equal(null, TrayActivityRules.TextKey(TrayActivity.Idle), "idle");
        });

        foreach (var size in new[] { 16, 32 })
        {
            run($"the {size} px app icon turns into a red tile with a white rocket of the same shape", () =>
            {
                var icon = AppIcon(size);
                var red = TrayActivityRules.RecordingPixels(icon);

                for (var i = 0; i < icon.Length; i++)
                    Equal(icon[i] >>> 24, red[i] >>> 24, $"transparency of pixel {i}");

                var opaque = red.Where(p => (p >>> 24) > 200).ToArray();
                var redTile = opaque.Count(p => R(p) > 230 && G(p) < 90 && B(p) < 90);
                var rocket = opaque.Count(p => G(p) > 200 && B(p) > 200);
                True(redTile > opaque.Length / 2, $"only {redTile} of {opaque.Length} pixels are red");
                True(rocket > opaque.Length / 50, $"only {rocket} of {opaque.Length} pixels show the rocket");
                True(icon.All(p => R(p) - G(p) < 60), "the normal icon is already red");
            });
        }
    }

    private static int R(int p) => (p >> 16) & 0xFF;
    private static int G(int p) => (p >> 8) & 0xFF;
    private static int B(int p) => p & 0xFF;

    /// <summary>The app icon's image of this size, top row first.</summary>
    internal static int[] AppIcon(int size)
    {
        var file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "app.ico"));
        for (var entry = 6; entry < 6 + 16 * BitConverter.ToUInt16(file, 4); entry += 16)
        {
            if (file[entry] != size) continue;
            var start = BitConverter.ToInt32(file, entry + 12);
            Equal(32, BitConverter.ToUInt16(file, start + 14), "bits per pixel");
            var pixels = new int[size * size];
            for (var y = 0; y < size; y++)
                for (var x = 0; x < size; x++)
                    pixels[(size - 1 - y) * size + x] = BitConverter.ToInt32(file, start + 40 + (y * size + x) * 4);
            return pixels;
        }

        throw new InvalidOperationException($"app.ico has no {size} px image");
    }
}
