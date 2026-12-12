using uniffi.hyperwhisper_core;

namespace HyperWhisper.SharedCore;

/// <summary>The two vocabulary file formats of issue #2409.</summary>
public enum PortableVocabularyTransferFormat
{
    Csv,
    Txt,
}

/// <summary>
/// One vocabulary term as a CSV or TXT file holds it. A null replacement means none. Distinct
/// from <see cref="PortableVocabularyEntry"/>, which is the phonetic pass's row.
/// </summary>
public sealed record PortableVocabularyTransferEntry(string Word, string? Replacement);

/// <summary>The rows a vocabulary file holds, in file order, and how many over-long words were dropped.</summary>
public sealed record PortableVocabularyTransferParse(IReadOnlyList<PortableVocabularyTransferEntry> Entries, int Skipped);

/// <summary>The bytes of a vocabulary file are not UTF-8 text.</summary>
public sealed class PortableVocabularyNotUtf8Exception(Exception inner)
    : Exception("The file is not UTF-8 text.", inner);

public static partial class SharedCoreBridge
{
    /// <summary>
    /// The text of a vocabulary file for <paramref name="entries"/> (issue #2409). The format is
    /// the core's (<c>hw_text::vocab_transfer</c>), pinned by
    /// <c>shared-conformance/vocabulary-transfer-vectors.json</c>.
    /// </summary>
    public static string VocabularyTransferWrite(
        PortableVocabularyTransferFormat format,
        IEnumerable<PortableVocabularyTransferEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var rows = entries.Select(entry => new HwVocabularyTransferEntry(entry.Word, entry.Replacement)).ToList();
        return HyperwhisperCoreMethods.VocabularyTransferWrite(ToHw(format), rows);
    }

    /// <summary>The rows a vocabulary file's text holds, before the merge into the store.</summary>
    public static PortableVocabularyTransferParse VocabularyTransferRead(PortableVocabularyTransferFormat format, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parse = HyperwhisperCoreMethods.VocabularyTransferRead(ToHw(format), text);
        var entries = parse.@entries
            .Select(entry => new PortableVocabularyTransferEntry(entry.@word, entry.@replacement))
            .ToList();
        return new PortableVocabularyTransferParse(entries, checked((int)parse.@skipped));
    }

    /// <summary>
    /// A vocabulary file's bytes as text: strict UTF-8 with one leading byte-order mark dropped.
    /// Throws <see cref="PortableVocabularyNotUtf8Exception"/> when the bytes are not UTF-8.
    /// </summary>
    public static string VocabularyTransferDecode(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        try
        {
            return HyperwhisperCoreMethods.VocabularyTransferDecode(bytes);
        }
        catch (HwVocabularyTransferException error)
        {
            throw new PortableVocabularyNotUtf8Exception(error);
        }
    }

    /// <summary>The longest word a vocabulary row may hold, in UTF-16 code units (#2390).</summary>
    public static int VocabularyMaxWordChars() => checked((int)HyperwhisperCoreMethods.VocabularyMaxWordChars());

    private static HwVocabularyTransferFormat ToHw(PortableVocabularyTransferFormat format) =>
        format == PortableVocabularyTransferFormat.Txt ? HwVocabularyTransferFormat.Txt : HwVocabularyTransferFormat.Csv;
}
