using HyperWhisper.Platform.Abstractions;
using HyperWhisper.Storage;

namespace HyperWhisper.PortableApplication.Transcription;

public interface ICompletedAudioTransformer
{
    /// <summary>
    /// Returns the path of the audio to keep. A new file leaves <paramref name="path"/> in place: the
    /// workflow deletes it once the History row that names the new file is saved.
    /// </summary>
    Task<PlatformResult<string>> TransformAsync(string path, CancellationToken cancellationToken = default);
}

public sealed class CompletedAudioRetention(
    Func<bool> keepAudio,
    PortableStorageLifecycleService storage,
    ICompletedAudioTransformer? transformer = null)
{
    private readonly Func<bool> _keepAudio = keepAudio ?? throw new ArgumentNullException(nameof(keepAudio));
    private readonly PortableStorageLifecycleService _storage = storage ?? throw new ArgumentNullException(nameof(storage));
    private readonly ICompletedAudioTransformer? _transformer = transformer;

    public bool ShouldKeepAudio => _keepAudio();

    /// <summary>
    /// Whether a History row may stop pointing at this file so the app can delete it: the file is in
    /// the app's recordings folder, or it is already gone. A file the user picked is neither.
    /// </summary>
    public bool CanRelease(string path) => !File.Exists(path) || _storage.IsAppOwnedRecording(path);

    public Task<StorageCleanupResult> DeleteAsync(string path, CancellationToken cancellationToken) =>
        _storage.EnforceKeepAudioAsync(path, keepAudio: false, cancellationToken);

    public Task<PlatformResult<string>> TransformAsync(string path, CancellationToken cancellationToken) =>
        _transformer is null
            ? Task.FromResult(PlatformResult<string>.Success(path))
            : _transformer.TransformAsync(path, cancellationToken);
}
