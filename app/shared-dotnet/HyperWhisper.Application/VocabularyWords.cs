using HyperWhisper.Data.Entities;

namespace HyperWhisper.PortableApplication.Persistence;

/// <summary>
/// A vocabulary word is one line (issues #1475, #1777). A pasted multi-line text becomes one
/// word per non-empty line; a snippet's replacement keeps its line breaks. The Windows page, the
/// Linux page and both backup imports split with the same rule as macOS
/// (<c>PersistenceController.vocabularyWordLines</c>).
/// </summary>
public static class VocabularyWords
{
    /// <summary>
    /// The longest word a backup import accepts (#2390). A provider prompt only ever uses the first
    /// 80 characters of a term (hw-text MAX_VOCABULARY_TERM_CHARS), so this is far above any real word.
    /// </summary>
    public const int MaxWordChars = 1000;

    // The characters Foundation's CharacterSet.newlines holds, so all three heads split alike.
    private static readonly char[] LineBreaks = ['\n', '\u000B', '\u000C', '\r', '\u0085', '\u2028', '\u2029'];

    /// <summary>
    /// One trimmed word per non-empty line. Single-line input comes back as one trimmed word;
    /// blank input comes back empty.
    /// </summary>
    public static IReadOnlyList<string> SplitLines(string? text) =>
        string.IsNullOrEmpty(text)
            ? []
            : text.Split(LineBreaks, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Split old backup words in file order. A standalone entry takes priority over
    /// a duplicate split line. The first retained line keeps the original id.
    /// </summary>
    public static List<VocabularyItem> PrepareBackupImport(List<VocabularyItem> vocabulary)
    {
        ArgumentNullException.ThrowIfNull(vocabulary);
        var seen = vocabulary.Where(item => !HasLineBreak(item.Word))
            .Select(item => item.Word.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new List<VocabularyItem>(vocabulary.Count);
        foreach (var item in vocabulary)
        {
            // Keep blank rows for the importer's existing validation.
            if (!HasLineBreak(item.Word) || string.IsNullOrWhiteSpace(item.Word))
            {
                item.Word = item.Word.Trim();
                item.SortOrder = result.Count;
                result.Add(item);
                continue;
            }

            var first = true;
            foreach (var line in SplitLines(item.Word))
            {
                if (!seen.Add(line)) continue;
                result.Add(new VocabularyItem
                {
                    Id = first ? item.Id : Guid.NewGuid(), Word = line, Replacement = item.Replacement,
                    Source = item.Source, CreatedDate = item.CreatedDate, SortOrder = result.Count
                });
                first = false;
            }
        }
        return result;
    }

    /// <summary>True when <paramref name="word"/> holds a line break anywhere.</summary>
    public static bool HasLineBreak(string? word) => word is not null && word.IndexOfAny(LineBreaks) >= 0;
}
