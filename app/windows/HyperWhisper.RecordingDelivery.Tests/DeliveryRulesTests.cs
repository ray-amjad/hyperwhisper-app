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
    }
}
