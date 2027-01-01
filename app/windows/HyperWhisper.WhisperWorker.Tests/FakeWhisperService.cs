using HyperWhisper.LocalInference;

namespace HyperWhisper.WhisperWorker.Tests;

/// <summary>An ILocalWhisperService that records what it was asked and answers as told.</summary>
internal sealed class FakeWhisperService : ILocalWhisperService
{
    public List<LocalWhisperLoadOptions> Loads { get; } = [];
    public List<LocalWhisperRequest> Requests { get; } = [];
    public Func<LocalWhisperLoadOptions, LocalWhisperResult> LoadResult { get; set; } =
        _ => LocalWhisperResult.Success(string.Empty, "Cpu: fake");
    public Func<LocalWhisperRequest, CancellationToken, Task<LocalWhisperResult>> TranscribeResult { get; set; } =
        (_, _) => Task.FromResult(LocalWhisperResult.Success("hello", "Cpu: fake") with
        {
            UnstrippedText = " hello [BLANK_AUDIO]",
            DetectedLanguage = "en",
            SegmentCount = 2,
        });
    public bool Disposed { get; private set; }

    public bool IsLoaded { get; private set; }
    public string? Runtime => IsLoaded ? "Cpu: fake" : null;

    public Task<LocalWhisperResult> LoadAsync(LocalWhisperLoadOptions options, CancellationToken cancellationToken = default)
    {
        Loads.Add(options);
        var result = LoadResult(options);
        IsLoaded = result.IsSuccess;
        return Task.FromResult(result);
    }

    public Task<LocalWhisperResult> TranscribeAsync(LocalWhisperRequest request, CancellationToken cancellationToken = default)
    {
        Requests.Add(request);
        return TranscribeResult(request, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}
