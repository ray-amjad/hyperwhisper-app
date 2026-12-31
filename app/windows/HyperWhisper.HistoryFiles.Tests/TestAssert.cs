namespace HyperWhisper.HistoryFiles.Tests;

internal static class TestAssert
{
    public static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static void Equal<T>(T expected, T actual, string what) =>
        Assert(EqualityComparer<T>.Default.Equals(expected, actual), $"{what}: expected '{expected}', got '{actual}'");

    public static void Near(double expected, double actual, double tolerance, string what) =>
        Assert(Math.Abs(expected - actual) <= tolerance, $"{what}: expected about {expected}, got {actual}");

    public static void Throws<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }

        throw new InvalidOperationException($"no {typeof(T).Name} was thrown");
    }
}
