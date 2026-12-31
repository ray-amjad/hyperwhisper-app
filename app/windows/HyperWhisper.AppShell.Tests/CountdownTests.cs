using HyperWhisper.Services.AppShell;
using static HyperWhisper.AppShell.Tests.TestAssert;

namespace HyperWhisper.AppShell.Tests;

internal static class CountdownTests
{
    public static void RunAll(Action<string, Action> run)
    {
        run("the time to the next cleaning counts down and ends at now", () =>
        {
            Equal("1:00:00", Countdown.Text(TimeSpan.FromHours(1)), "an hour");
            Equal("59:59", Countdown.Text(TimeSpan.FromMilliseconds(3_599_900)), "just under an hour");
            Equal("4:07", Countdown.Text(TimeSpan.FromSeconds(247)), "4 minutes and 7 seconds");
            Equal("0:01", Countdown.Text(TimeSpan.FromSeconds(1)), "a second");
            Equal(null, Countdown.Text(TimeSpan.FromMilliseconds(999)), "less than a second");
            Equal(null, Countdown.Text(TimeSpan.FromSeconds(-30)), "a check that is late");
        });
    }
}
