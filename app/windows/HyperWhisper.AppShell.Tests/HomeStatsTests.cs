using static HyperWhisper.AppShell.Tests.TestAssert;

namespace HyperWhisper.AppShell.Tests;

internal static class HomeStatsTests
{
    public static void RunAll(Action<string, Action> run)
    {
        run("Home shows the words of this year after those of this month, each number in its own column", () =>
        {
            var bar = XamlFile.Load("HomeStatsBar.xaml");
            var tiles = XamlFile.All(bar, "StackPanel").Where(p => XamlFile.Get(p, "Grid.Column") != null).ToList();
            var captions = tiles.Select(t => XamlFile.All(t, "TextBlock")
                .Select(b => XamlFile.LocKey(XamlFile.Get(b, "Text"))).Single(k => k != null)!).ToList();
            True(captions.SequenceEqual(
            [
                "home.stats.averageSpeed", "home.stats.wordsThisWeek", "home.stats.wordsThisMonth",
                "home.stats.wordsThisYear", "home.stats.savedThisWeek",
            ]), string.Join(", ", captions));
            True(captions.All(XamlFile.KnownKeys().Contains), "a caption has no text");
            True(XamlFile.All(tiles[3], "TextBlock").Any(b => XamlFile.Get(b, "Text") == "{Binding WordsThisYear, Mode=OneWay}"),
                "the year tile shows another number");

            var columns = tiles[0].Parent!.Elements().Select(e => XamlFile.Get(e, "Grid.Column")).Where(c => c != null).ToList();
            Equal(XamlFile.All(bar, "ColumnDefinition").Count() - 2, columns.Count, "filled columns, less the two inside the last tile");
            Equal(columns.Count, columns.Distinct().Count(), "columns used once");
        });
    }
}
