namespace HyperWhisper.Services;

/// <summary>Whether a model that is not downloaded keeps a mode from being saved.</summary>
internal static class MissingModelSaveRule
{
    /// <summary>
    /// A mode cannot be switched to a missing model. But the mode's own model can go missing (a
    /// restore, or a delete in the Model Library), and its other settings must still save.
    /// </summary>
    /// <param name="selected">The model picked in the editor.</param>
    /// <param name="stored">The model the mode was saved with. Null for a new mode.</param>
    internal static bool BlocksSave(string selected, bool isDownloaded, string? stored) =>
        !isDownloaded && selected != stored;
}
