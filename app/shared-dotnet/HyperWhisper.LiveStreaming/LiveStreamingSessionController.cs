using System.Runtime.CompilerServices;
using System.Threading.Channels;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.Platform.Abstractions.Audio;
using HyperWhisper.SharedCore;

namespace HyperWhisper.LiveStreaming;

public sealed record LiveStreamingSessionRequest(
    LiveTranscriptionConfig Config,
    string AudioDeviceId = "default",
    int ChannelCount = 1);

public sealed record LiveStreamingSessionOutcome(
    LiveTranscriptionResult Transcription,
    PlatformError? CaptureFailure,
    TimeSpan CaptureDuration)
{
    public bool IsSuccess => CaptureFailure is null && Transcription.IsSuccess;
}

public enum LiveStreamingConnectionState
{
    Connecting,
    Connected,
    Reconnecting,
    Error,
}

public interface ILiveTranscriber
{
    Task<LiveTranscriptionResult> TranscribeAsync(
        LiveTranscriptionConfig config,
        IAsyncEnumerable<ReadOnlyMemory<byte>> audio,
        CancellationToken cancellationToken = default);
}

public interface ILiveCloudTranscriber : ILiveTranscriber;

public sealed class SharedCoreLiveCloudTranscriber(LiveCloudTranscriptionService service) : ILiveCloudTranscriber
{
    private readonly LiveCloudTranscriptionService _service =
        service ?? throw new ArgumentNullException(nameof(service));

    public Task<LiveTranscriptionResult> TranscribeAsync(
        LiveTranscriptionConfig config,
        IAsyncEnumerable<ReadOnlyMemory<byte>> audio,
        CancellationToken cancellationToken = default) =>
        _service.TranscribeAsync(config, audio, cancellationToken);
}

/// <summary>
/// Owns one live capture session. A normal Stop completes the PCM stream so the
/// provider receives its commit/final frame; Cancel aborts the provider session.
/// </summary>
public sealed class LiveStreamingSessionController : IAsyncDisposable, IAudioBlockPeakSource
{
    private const int ChannelCapacity = 128;
    private readonly object _gate = new();
    private readonly IStreamingAudioCapture _capture;
    private readonly ILiveTranscriber _transcriber;
    private Channel<ReadOnlyMemory<byte>>? _audio;
    private CancellationTokenSource? _sessionCancellation;
    private CancellationTokenRegistration _externalCancellation;
    private Task<LiveStreamingSessionOutcome>? _completion;
    private PlatformError? _captureFailure;
    private bool _audioCompleted;
    private volatile bool _attemptReadAudio;
    private bool _bufferFilledUnread;
    private bool _starting;
    private bool _workerCompleted;
    private bool _disposed;

    public LiveStreamingSessionController(
        IStreamingAudioCapture capture,
        ILiveTranscriber transcriber)
    {
        _capture = capture ?? throw new ArgumentNullException(nameof(capture));
        _transcriber = transcriber ?? throw new ArgumentNullException(nameof(transcriber));
        _capture.AudioLevelChanged += OnAudioLevelChanged;
        if (_capture is IAudioBlockPeakSource peaks) peaks.BlockPeakDbfs += OnBlockPeakDbfs;
    }

    public event EventHandler<float>? AudioLevelChanged;
    public event EventHandler<LiveStreamingConnectionState>? ConnectionStateChanged;

    /// <summary>Each captured chunk's peak in dBFS, relayed from a capture that reports it (#2411).</summary>
    public event EventHandler<double>? BlockPeakDbfs;

    public bool IsRunning
    {
        get
        {
            lock (_gate) return _starting || _completion is { IsCompleted: false };
        }
    }

    public Task<LiveStreamingSessionOutcome>? Completion
    {
        get
        {
            lock (_gate) return _completion;
        }
    }

    public PlatformResult Start(
        LiveStreamingSessionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        Channel<ReadOnlyMemory<byte>> channel;
        CancellationTokenSource sessionCancellation;
        TaskCompletionSource<LiveStreamingSessionOutcome> completionSource;
        CancellationTokenRegistration previousRegistration;
        CancellationTokenSource? previousCancellation;
        lock (_gate)
        {
            if (_disposed)
                return PlatformResult.Failure("streaming_disposed", "The live transcription controller is disposed.");
            if (_starting || _completion is { IsCompleted: false })
                return PlatformResult.Failure("streaming_already_active", "A live transcription session is already active.");

            previousRegistration = _externalCancellation;
            _externalCancellation = default;
            previousCancellation = _sessionCancellation;
            _captureFailure = null;
            _audioCompleted = false;
            _bufferFilledUnread = false;
            _workerCompleted = false;
            channel = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(ChannelCapacity)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait,
                AllowSynchronousContinuations = false,
            });
            sessionCancellation = new CancellationTokenSource();
            completionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _audio = channel;
            _sessionCancellation = sessionCancellation;
            _completion = completionSource.Task;
            _starting = true;
        }
        previousRegistration.Dispose();
        previousCancellation?.Dispose();
        _capture.AudioChunkAvailable += OnAudioChunkAvailable;
        _capture.CaptureStopped += OnCaptureStopped;

        AudioRecordingOptions options;
        try
        {
            options = new AudioRecordingOptions(
                string.IsNullOrWhiteSpace(request.AudioDeviceId) ? "default" : request.AudioDeviceId,
                LiveCloudTranscriptionService.GetRequiredSampleRate(request.Config.Provider),
                BitsPerSample: 16,
                ChannelCount: request.ChannelCount);
        }
        catch (ArgumentOutOfRangeException)
        {
            return RollBackFailedStart(
                PlatformResult.Failure("streaming_provider_unsupported", "The live transcription provider is not supported."),
                request.Config.Provider, channel, sessionCancellation, completionSource);
        }

        PlatformResult started;
        try
        {
            started = _capture.Start(options);
        }
        catch (Exception)
        {
            try { _capture.Stop(); } catch { }
            return RollBackFailedStart(
                PlatformResult.Failure("streaming_capture_start_failed", "Live audio capture could not be started."),
                request.Config.Provider, channel, sessionCancellation, completionSource);
        }
        if (started.IsFailure)
        {
            return RollBackFailedStart(
                started, request.Config.Provider, channel, sessionCancellation, completionSource);
        }

        RaiseConnectionState(LiveStreamingConnectionState.Connecting);
        var worker = CompleteSessionAsync(
            request.Config,
            TrackReads(channel.Reader.ReadAllAsync(sessionCancellation.Token)),
            sessionCancellation.Token);
        _ = RelayCompletionAsync(worker, completionSource);
        lock (_gate)
        {
            _starting = false;
        }
        if (cancellationToken.CanBeCanceled)
        {
            var registration = cancellationToken.Register(
                static state => ((LiveStreamingSessionController)state!).RequestCancellation(), this);
            var disposeRegistration = false;
            lock (_gate)
            {
                if (_disposed || _workerCompleted) disposeRegistration = true;
                else _externalCancellation = registration;
            }
            if (disposeRegistration) registration.Dispose();
        }
        return PlatformResult.Success();
    }

    private PlatformResult RollBackFailedStart(
        PlatformResult failure,
        LiveTranscriptionProvider provider,
        Channel<ReadOnlyMemory<byte>> channel,
        CancellationTokenSource sessionCancellation,
        TaskCompletionSource<LiveStreamingSessionOutcome> completionSource)
    {
        channel.Writer.TryComplete();
        Unsubscribe();
        lock (_gate)
        {
            if (ReferenceEquals(_audio, channel)) _audio = null;
            if (ReferenceEquals(_sessionCancellation, sessionCancellation)) _sessionCancellation = null;
            if (ReferenceEquals(_completion, completionSource.Task)) _completion = null;
            _starting = false;
        }
        sessionCancellation.Dispose();
        completionSource.TrySetResult(new LiveStreamingSessionOutcome(
            new LiveTranscriptionResult(null, new LiveTranscriptionFailure(
                LiveTranscriptionFailureCode.InvalidRequest, failure.Error!.Message, provider), 0, 0),
            failure.Error,
            TimeSpan.Zero));
        return failure;
    }

    private static async Task RelayCompletionAsync(
        Task<LiveStreamingSessionOutcome> worker,
        TaskCompletionSource<LiveStreamingSessionOutcome> completionSource)
    {
        try
        {
            completionSource.TrySetResult(await worker.ConfigureAwait(false));
        }
        catch (OperationCanceledException cancellation)
        {
            completionSource.TrySetCanceled(cancellation.CancellationToken);
        }
        catch (Exception error)
        {
            completionSource.TrySetException(error);
        }
    }

    public async Task<LiveStreamingSessionOutcome> StopAsync(CancellationToken cancellationToken = default)
    {
        Task<LiveStreamingSessionOutcome> completion;
        lock (_gate)
        {
            completion = _completion ?? throw new InvalidOperationException("No live transcription session has been started.");
        }
        _capture.Stop();
        CompleteAudio();
        return await completion.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<LiveStreamingSessionOutcome> CancelAsync(CancellationToken cancellationToken = default)
    {
        Task<LiveStreamingSessionOutcome> completion;
        lock (_gate)
        {
            completion = _completion ?? throw new InvalidOperationException("No live transcription session has been started.");
        }
        RequestCancellation();
        return await completion.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<LiveStreamingSessionOutcome> CompleteSessionAsync(
        LiveTranscriptionConfig config,
        IAsyncEnumerable<ReadOnlyMemory<byte>> audio,
        CancellationToken cancellationToken)
    {
        LiveTranscriptionResult transcription;
        LiveTranscriptionFailure? transportFailure = null;
        try
        {
            // The reconnect budget and back-off are the shared core's
            // (hw_net::live::LiveReconnect, this head's preset: 2 reconnects per
            // session at 250 ms x attempt). Every failed TranscribeAsync is one
            // drop; whether it may reconnect at all stays CanReconnect's call.
            using var reconnect = new PortableLiveReconnect(PortableLiveReconnectPreset.SharedDotnet);
            while (true)
            {
                _attemptReadAudio = false;
                transcription = await _transcriber.TranscribeAsync(config, audio, cancellationToken).ConfigureAwait(false);
                _attemptReadAudio = false;
                if (transcription.Failure is { Code: not LiveTranscriptionFailureCode.Cancelled } attemptFailure)
                    transportFailure = attemptFailure;
                if (transcription.IsSuccess || !CanReconnect(transcription.Failure)
                    || !_capture.IsCapturing || cancellationToken.IsCancellationRequested)
                    break;
                var next = reconnect.OnDrop(Environment.TickCount64, closeCode: null, upgradeStatus: null, ending: false);
                if (next.Kind != PortableLiveReconnectActionKind.Reconnect)
                    break;
                RaiseConnectionState(LiveStreamingConnectionState.Reconnecting);
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(next.DelayMs), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (BufferFilledUnread())
                {
                    // #1253: our own buffer-full cancel, not the user's: end with the
                    // last transport failure below. A user cancel still propagates.
                    break;
                }
                RaiseConnectionState(LiveStreamingConnectionState.Connecting);
            }
            RaiseConnectionState(transcription.IsSuccess
                ? LiveStreamingConnectionState.Connected
                : LiveStreamingConnectionState.Error);
        }
        finally
        {
            if (_capture.IsCapturing) _capture.Stop();
            CompleteAudio();
            Unsubscribe();
            CancellationTokenRegistration registration;
            lock (_gate)
            {
                _workerCompleted = true;
                registration = _externalCancellation;
                _externalCancellation = default;
            }
            await registration.DisposeAsync().ConfigureAwait(false);
        }

        PlatformError? failure;
        bool filledUnread;
        lock (_gate) (failure, filledUnread) = (_captureFailure, _bufferFilledUnread);
        // #1253: the buffer filled while no transport attempt was reading it (connect
        // hanging, back-off, or the worker already failed). That is a connection
        // fault, not slow consumption: report the last real transport failure, or the
        // service's own connect timeout when the connect never got that far.
        if (filledUnread && failure is null && !transcription.IsSuccess)
            transcription = transcription with
            {
                Failure = transportFailure ?? new LiveTranscriptionFailure(
                    LiveTranscriptionFailureCode.Timeout, "The streaming connection timed out.", config.Provider),
            };
        return new LiveStreamingSessionOutcome(transcription, failure, _capture.Duration);
    }

    private bool BufferFilledUnread()
    {
        lock (_gate) return _bufferFilledUnread;
    }

    /// <summary>
    /// Whether a fresh socket could plausibly succeed where this one failed.
    ///
    /// <c>IsTerminal</c> is checked first and it is the point of issue #281: an
    /// error frame from any provider arrives as
    /// <see cref="LiveTranscriptionFailureCode.ProviderUnavailable"/>, so
    /// "Credit balance exhausted" from HyperWhisper Cloud — the default
    /// provider — used to be indistinguishable from a passing outage and earned
    /// a retry that could only fail the same way, twice more, before telling the
    /// user the wrong thing. macOS has suppressed that since
    /// <c>StreamingProviderErrorPolicy</c> shipped; this is the same rule, from
    /// the same source.
    /// </summary>
    private static bool CanReconnect(LiveTranscriptionFailure? failure) =>
        failure is { IsTerminal: false }
        && failure.Code is LiveTranscriptionFailureCode.Network
            or LiveTranscriptionFailureCode.Timeout
            or LiveTranscriptionFailureCode.ProviderUnavailable;

    private void RaiseConnectionState(LiveStreamingConnectionState state)
    {
        var handlers = ConnectionStateChanged;
        if (handlers is null) return;
        foreach (EventHandler<LiveStreamingConnectionState> handler in handlers.GetInvocationList())
            try { handler(this, state); } catch { }
    }

    private void OnAudioChunkAvailable(object? sender, ReadOnlyMemory<byte> chunk)
    {
        if (chunk.IsEmpty) return;
        Channel<ReadOnlyMemory<byte>>? audio;
        lock (_gate) audio = _audio;
        if (audio is null) return;
        var owned = (ReadOnlyMemory<byte>)chunk.ToArray();
        if (!audio.Writer.TryWrite(owned))
        {
            lock (_gate)
            {
                // A completed channel refuses a late chunk by design (Stop, a capture
                // failure, the worker ending); only a full one is a buffer failure.
                if (_audioCompleted) return;
                if (!_attemptReadAudio) _bufferFilledUnread = true;
                else _captureFailure ??= new PlatformError(
                    "streaming_audio_buffer_full", "Live audio could not be consumed quickly enough.");
            }
            CancelTransport();
        }
    }

    /// <summary>Marks the current transport attempt as one that is draining the buffer.</summary>
    private async IAsyncEnumerable<ReadOnlyMemory<byte>> TrackReads(
        IAsyncEnumerable<ReadOnlyMemory<byte>> audio,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var chunk in audio.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            _attemptReadAudio = true;
            yield return chunk;
        }
    }

    private void OnCaptureStopped(object? sender, PlatformError? error)
    {
        if (error is not null)
        {
            lock (_gate) _captureFailure ??= error;
        }
        CompleteAudio();
    }

    private void OnAudioLevelChanged(object? sender, float level)
    {
        var handlers = AudioLevelChanged;
        if (handlers is null) return;
        var normalized = float.IsFinite(level) ? Math.Clamp(level, 0, 1) : 0;
        foreach (EventHandler<float> handler in handlers.GetInvocationList())
            try { handler(this, normalized); } catch { }
    }

    private void OnBlockPeakDbfs(object? sender, double peakDbfs)
    {
        var handlers = BlockPeakDbfs;
        if (handlers is null) return;
        foreach (EventHandler<double> handler in handlers.GetInvocationList())
            try { handler(this, peakDbfs); } catch { }
    }

    private void CompleteAudio()
    {
        Channel<ReadOnlyMemory<byte>>? audio;
        lock (_gate)
        {
            audio = _audio;
            _audioCompleted = true;
        }
        audio?.Writer.TryComplete();
    }

    private void RequestCancellation()
    {
        CancelTransport();
        if (_capture.IsCapturing) _capture.Stop();
    }

    private void CancelTransport()
    {
        CancellationTokenSource? cancellation;
        lock (_gate) cancellation = _sessionCancellation;
        try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
        CompleteAudio();
    }

    private void Unsubscribe()
    {
        _capture.AudioChunkAvailable -= OnAudioChunkAvailable;
        _capture.CaptureStopped -= OnCaptureStopped;
    }

    public async ValueTask DisposeAsync()
    {
        Task<LiveStreamingSessionOutcome>? completion;
        CancellationTokenRegistration registration;
        CancellationTokenSource? sessionCancellation;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            completion = _completion;
        }
        if (completion is { IsCompleted: false })
        {
            RequestCancellation();
            try { await completion.ConfigureAwait(false); } catch { }
        }
        Unsubscribe();
        _capture.AudioLevelChanged -= OnAudioLevelChanged;
        if (_capture is IAudioBlockPeakSource peaks) peaks.BlockPeakDbfs -= OnBlockPeakDbfs;
        AudioLevelChanged = null;
        BlockPeakDbfs = null;
        ConnectionStateChanged = null;
        lock (_gate)
        {
            registration = _externalCancellation;
            _externalCancellation = default;
            sessionCancellation = _sessionCancellation;
            _sessionCancellation = null;
            _audio = null;
        }
        registration.Dispose();
        sessionCancellation?.Dispose();
        _capture.Dispose();
    }
}
