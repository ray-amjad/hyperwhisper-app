using HyperWhisper.Services;
using static HyperWhisper.RecordingDelivery.Tests.TestAssert;

namespace HyperWhisper.RecordingDelivery.Tests;

internal static class ClipboardExtraFormatsTests
{
    internal static void RunAll(Action<string, Action> run)
    {
        run("clipboard snapshot: a copy from Excel keeps its own formats and leaves the links out", () =>
        {
            var plan = ClipboardExtraFormats.Plan(
                ["EnhancedMetafile", "MetaFilePict", "Bitmap", "XML Spreadsheet", "HTML Format", "UnicodeText", "Text", "Csv",
                 "Hyperlink", "Biff12", "Biff8", "Object Descriptor", "Embed Source", "Link Source", "Ole Private Data", "Biff12", ""],
                ["UnicodeText", "HTML Format"]);
            That(plan.SequenceEqual(["XML Spreadsheet", "Biff12", "Biff8", "Hyperlink"]), $"the plan is [{string.Join(", ", plan)}]");
        });

        run("clipboard snapshot: the note that hides a password from the history is read first", () =>
        {
            var plan = ClipboardExtraFormats.Plan(["custom", "Biff8", "ExcludeClipboardContentFromMonitorProcessing"], []);
            That(plan.SequenceEqual(["ExcludeClipboardContentFromMonitorProcessing", "Biff8", "custom"]), $"the plan is [{string.Join(", ", plan)}]");
        });

        run("clipboard snapshot: a format already saved is not read twice", () =>
            Equal(0, ClipboardExtraFormats.Plan(["custom"], ["custom"]).Count, "planned formats"));

        run("clipboard snapshot: it stops at the time limit and skips what is too large", () =>
        {
            var clock = TimeSpan.Zero;
            var kept = ClipboardExtraFormats.Read(["huge", "small", "broken", "slow", "late"], (format, left) =>
            {
                Equal(format is "huge" or "small", left == ClipboardExtraFormats.MaxTotalBytes, $"{format} sees the whole budget");
                if (format == "slow") clock = ClipboardExtraFormats.MaxTime;
                return format switch
                {
                    "huge" => new byte[ClipboardExtraFormats.MaxTotalBytes + 1],
                    "broken" => null,
                    _ => [1, 2, 3],
                };
            }, () => clock);
            That(kept.Keys.SequenceEqual(["small", "slow"]), $"kept [{string.Join(", ", kept.Keys)}]");
            Equal(3, kept["small"].Length, "bytes of the small format");
        });
    }
}
