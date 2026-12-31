using HyperWhisper.Services.AppShell;
using static HyperWhisper.AppShell.Tests.TestAssert;

namespace HyperWhisper.AppShell.Tests;

internal static class LastPageTests
{
    private enum Page { Home, Modes, History }

    public static void RunAll(Action<string, Action> run)
    {
        run("the app opens on the page used last, and on Home when it cannot tell", () =>
        {
            foreach (var page in Enum.GetValues<Page>())
                Equal(page, LastPage.Restore(page.ToString(), Page.Home), $"stored {page}");
            foreach (var stored in new[] { null, "", "2", "history", "RemovedPage" })
                Equal(Page.Home, LastPage.Restore(stored, Page.Home), $"stored '{stored}'");
        });
    }
}
