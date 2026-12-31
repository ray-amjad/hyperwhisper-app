using HyperWhisper.Services.AppShell;
using static HyperWhisper.AppShell.Tests.TestAssert;

namespace HyperWhisper.AppShell.Tests;

internal static class MissingKeyNoticeTests
{
    public static void RunAll(Action<string, Action> run)
    {
        run("Home names the provider only when the mode's own speech key is missing", () =>
        {
            Equal("OpenAI", MissingKeyNotice.Provider(true, true, false, "OpenAI"), "own key, none saved");
            Equal(null, MissingKeyNotice.Provider(true, true, true, "OpenAI"), "own key, saved");
            Equal(null, MissingKeyNotice.Provider(true, false, false, "HyperWhisper Cloud"), "HyperWhisper Cloud");
            Equal(null, MissingKeyNotice.Provider(false, true, false, "OpenAI"), "a model on this PC");
        });
    }
}
