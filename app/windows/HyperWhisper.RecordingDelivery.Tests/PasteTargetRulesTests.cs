using HyperWhisper.Services;
using static HyperWhisper.RecordingDelivery.Tests.TestAssert;

namespace HyperWhisper.RecordingDelivery.Tests;

internal static class PasteTargetRulesTests
{
    internal static void RunAll(Action<string, Action> run)
    {
        run("paste target: a button or a file in a list takes no text", () =>
        {
            foreach (var type in new[] { "Button", "ListItem", "TreeItem", "MenuItem", "TabItem", "Slider" })
                That(PasteTargetRules.IsCertainlyNotText(new FocusedElement(type, false, false, false)), $"{type} was taken for a text field");
        });

        run("paste target: anything that may hold text still gets the paste", () =>
        {
            foreach (var type in new string?[] { "Edit", "Document", "Pane", "Group", "Custom", "DataItem", "Table", "Window", "ComboBox", "Text", null, "" })
                That(!PasteTargetRules.IsCertainlyNotText(new FocusedElement(type, false, false, false)), $"{type ?? "an unknown element"} was refused");

            That(!PasteTargetRules.IsCertainlyNotText(new FocusedElement("ListItem", true, false, false)), "a list item with text in it was refused");
            That(!PasteTargetRules.IsCertainlyNotText(new FocusedElement("TreeItem", false, true, false)), "a tree item being renamed was refused");
            That(!PasteTargetRules.IsCertainlyNotText(new FocusedElement("List", false, false, true)), "a window with a text caret was refused");
        });

        run("paste target: remote desktop apps are known by their process", () =>
        {
            That(PasteTargetRules.IsRemoteDesktop("mstsc") && PasteTargetRules.IsRemoteDesktop("MSRDC"), "Remote Desktop was not recognised");
            That(!PasteTargetRules.IsRemoteDesktop("notepad") && !PasteTargetRules.IsRemoteDesktop("") && !PasteTargetRules.IsRemoteDesktop(null),
                "a local app was taken for a remote desktop");
        });
    }
}
