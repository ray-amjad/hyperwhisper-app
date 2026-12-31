using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux.Platform.Desktop;

/// <param name="OwnWindow">The user is in HyperWhisper itself, or in no app at all.</param>
public sealed record LinuxContextCaptureOutcome(ApplicationContextSnapshot? Snapshot, PlatformError? ContextFailure = null)
{
    public bool OwnWindow => Snapshot is null && ContextFailure is null;
}

public sealed record LinuxScreenTextOutcome(string? Text, PlatformError? Failure = null);

/// <summary>
/// Gathers application metadata, and the text on the screen when the active mode asks for it. The two
/// are apart because metadata is quick and screen text is not: a recording must not wait for it.
/// </summary>
public sealed class LinuxContextCaptureCoordinator(
    IApplicationContextProvider contextProvider,
    IScreenOcrService screenOcr)
{
    public const int MaximumScreenCharacters = 2000;

    private readonly IApplicationContextProvider _contextProvider =
        contextProvider ?? throw new ArgumentNullException(nameof(contextProvider));
    private readonly IScreenOcrService _screenOcr =
        screenOcr ?? throw new ArgumentNullException(nameof(screenOcr));

    public async ValueTask<LinuxContextCaptureOutcome> CaptureAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var context = await _contextProvider.GatherAsync(cancellationToken).ConfigureAwait(false);
            return context.IsSuccess ? new(context.Value) : new(null, context.Error);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            return new(null, new PlatformError("application_context_failed", "Application context could not be gathered."));
        }
    }

    /// <summary>
    /// Whether the screen may be read for this recording: never when HyperWhisper is in front, as on the
    /// Mac, and never with a password manager open, because its screen must not be read at all.
    /// </summary>
    public static bool MayReadScreen(LinuxContextCaptureOutcome context) =>
        !context.OwnWindow && context.Snapshot?.AppType != "sensitive";

    /// <summary>Never throws: a dictation goes on without the screen's text.</summary>
    public async Task<LinuxScreenTextOutcome> ReadScreenTextAsync(IReadOnlyList<string?> languages, CancellationToken cancellationToken)
    {
        try
        {
            var ocr = await (_screenOcr is ILanguageScreenOcrService byLanguage
                ? byLanguage.CaptureAndRecognizeAsync(MaximumScreenCharacters, languages, cancellationToken)
                : _screenOcr.CaptureAndRecognizeAsync(MaximumScreenCharacters, cancellationToken)).ConfigureAwait(false);
            return ocr.IsSuccess ? new(Normalize(ocr.Value)) : new(null, ocr.Error);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return new(null); }
        catch
        {
            return new(null, new PlatformError("screen_ocr_failed", "Screen recognition could not be completed."));
        }
    }

    private static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = value.Trim();
        return normalized.Length <= MaximumScreenCharacters ? normalized : normalized[..MaximumScreenCharacters];
    }
}
