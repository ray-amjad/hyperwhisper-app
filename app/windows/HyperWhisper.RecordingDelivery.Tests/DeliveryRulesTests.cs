using HyperWhisper.Models;
using HyperWhisper.Services;
using static HyperWhisper.RecordingDelivery.Tests.TestAssert;

namespace HyperWhisper.RecordingDelivery.Tests;

internal static class DeliveryRulesTests
{
    internal static void RunAll(Action<string, Action> run)
    {
        run("clipboard after delivery: only a real paste brings the old clipboard back", () =>
        {
            Equal(ClipboardAfterDelivery.RestoreUserContent, DeliveryRules.ClipboardAfter(SmartPasteResult.Pasted), "pasted");
            Equal(ClipboardAfterDelivery.KeepTranscript, DeliveryRules.ClipboardAfter(SmartPasteResult.CopiedToClipboard), "not pasted");
            Equal(ClipboardAfterDelivery.LeaveAsIs, DeliveryRules.ClipboardAfter(SmartPasteResult.SecureFieldSkipped), "password field");
            Equal(ClipboardAfterDelivery.RestoreUserContent, DeliveryRules.ClipboardAfter(SmartPasteResult.Failed), "nothing written");
        });

        run("recording bar after delivery: it stays only while the text is on the clipboard and nowhere else", () =>
        {
            That(DeliveryRules.BarStays(SmartPasteResult.CopiedToClipboard), "it closed on text that was not pasted");
            That(DeliveryRules.BarStays(SmartPasteResult.SecureFieldSkipped), "it closed on a password field");
            That(!DeliveryRules.BarStays(SmartPasteResult.Pasted), "it stayed after a paste");
            That(!DeliveryRules.BarStays(SmartPasteResult.Failed), "it stayed with nothing to copy");
        });
    }
}
