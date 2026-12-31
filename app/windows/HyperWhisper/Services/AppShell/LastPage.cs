namespace HyperWhisper.Services.AppShell;

/// <summary>Reads the page the main window showed last out of the settings file.</summary>
public static class LastPage
{
    /// <summary>
    /// The stored page, or <paramref name="fallback"/> when none is stored or this version has no
    /// page of that name. Only an exact name counts: "3" is not a page.
    /// </summary>
    public static TPage Restore<TPage>(string? stored, TPage fallback) where TPage : struct, Enum
    {
        foreach (var page in Enum.GetValues<TPage>())
        {
            if (string.Equals(page.ToString(), stored, StringComparison.Ordinal)) return page;
        }

        return fallback;
    }
}
