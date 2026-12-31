using HyperWhisper.Platform.Abstractions;
using HyperWhisper.Platform.Abstractions.Audio;

namespace HyperWhisper.Linux.Platform.Audio;

public sealed class PulseAudioRecorder : IAudioRecorder, IAudioBlockPeakSource, ICaptureContinuity
{
    public const string MicrophoneLostCode = "audio_microphone_lost";
    public const string WriteFailedCode = "audio_write_failed";

    // The macOS DeviceAudioRecorder numbers.
    private const int MaximumFailures = 3;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(500);
    // PulseAudio delivers about every 20 ms, silence included. A Bluetooth headset can take seconds to begin.
    private static readonly TimeSpan Stalled = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan NeverStarted = TimeSpan.FromSeconds(10);

    private readonly object _gate = new();
    private readonly IPulseAudioApi _api;
    private readonly IAppPaths _paths;
    private readonly PulseMicrophoneFailover? _failover;
    private AudioRecordingOptions? _options;
    private PulseCaptureFeed? _feed;
    private volatile string? _microphoneId;
    private volatile string? _removedMicrophoneId;
    private volatile int _attempt;
    private FileStream? _output;
    private Task? _captureTask;
    private volatile bool _stopRequested;
    private string? _outputPath;
    private WaveFormat? _format;
    private long _dataBytes;
    private PlatformError? _captureError;
    private bool _disposed;

    /// <param name="failover">Null ends the recording with its microphone.</param>
    public PulseAudioRecorder(IAppPaths paths, PulseMicrophoneFailover? failover = null)
        : this(new PulseAudioApi(), paths, failover)
    {
    }

    internal PulseAudioRecorder(IPulseAudioApi api, IAppPaths paths, PulseMicrophoneFailover? failover = null)
    {
        _failover = failover;
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
    }

    public event EventHandler<float>? AudioLevelChanged;

    /// <summary>Each fragment's peak in dBFS, from the raw samples (#2411).</summary>
    public event EventHandler<double>? BlockPeakDbfs;

    public event EventHandler<AudioInputDevice>? MicrophoneReplaced;
    public event EventHandler<PlatformError>? CaptureLost;

    public bool IsRecording { get; private set; }
    public TimeSpan Duration => _format is null || _format.BytesPerSecond == 0
        ? TimeSpan.Zero
        : TimeSpan.FromSeconds((double)Interlocked.Read(ref _dataBytes) / _format.BytesPerSecond);

    public string? RecordingPath { get { lock (_gate) return _outputPath; } }

    public PulseAudioCapabilities GetCapabilities() => _api.GetCapabilities();

    public PlatformResult Start(AudioRecordingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (_gate)
        {
            if (_disposed)
            {
                return PlatformResult.Failure("audio_recorder_disposed", "The audio recorder is disposed.");
            }

            if (IsRecording)
            {
                return PlatformResult.Failure("audio_already_recording", "Audio recording is already active.");
            }

            if (options.SampleRate <= 0 || options.ChannelCount <= 0 || options.BitsPerSample != 16)
            {
                return PlatformResult.Failure("audio_format_unsupported", "PulseAudio recording requires positive-rate 16-bit PCM.");
            }

            if (!_api.GetCapabilities().Available)
            {
                return PlatformResult.Failure("pulse_unavailable", "PulseAudio compatibility libraries are unavailable.");
            }

            var opened = _api.OpenRecord(options);
            if (opened.IsFailure)
            {
                return PlatformResult.Failure(opened.Error!.Code, opened.Error.Message);
            }

            try
            {
                Directory.CreateDirectory(
                    _paths.RecordingsDirectory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                _outputPath = Path.Combine(_paths.RecordingsDirectory, $"recording-{Guid.NewGuid():N}.wav");
                _output = new FileStream(_outputPath, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.Read,
                    Options = FileOptions.WriteThrough,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                });
                _format = new WaveFormat(options.SampleRate, (short)options.BitsPerSample, (short)options.ChannelCount);
                // The length fields are a placeholder until CaptureLoop patches them on stop.
                // A crash in between leaves them at zero, which readers survive because
                // PcmWaveHeader recomputes the payload length from the file itself.
                WaveFile.WriteHeader(_output, _format, 0);
                _output.Position = WaveFile.HeaderSize;
                _options = options;
                _microphoneId = options.DeviceId;
                _removedMicrophoneId = null;
                _failover?.Reset();
                _feed = new PulseCaptureFeed(() => opened, _format.FragmentBytes);
                _dataBytes = 0;
                _captureError = null;
                _stopRequested = false;
                IsRecording = true;
                _captureTask = Task.Run(CaptureLoop);
                return PlatformResult.Success();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                opened.Value!.Dispose();
                var created = _output is not null;
                SafeDispose(ref _output);
                // On a full disk the file can be made but not written. Nothing was recorded in it.
                if (created) try { File.Delete(_outputPath!); } catch { }
                return PlatformResult.Failure("audio_output_failed", "The recording file could not be created securely.");
            }
        }
    }

    public PlatformResult<string> Stop()
    {
        Task? task;
        lock (_gate)
        {
            if (!IsRecording && _captureTask is null)
            {
                return PlatformResult<string>.Failure("audio_not_recording", "Audio recording is not active.");
            }

            _stopRequested = true;
            task = _captureTask;
        }

        try
        {
            task?.GetAwaiter().GetResult();
        }
        catch
        {
        }

        lock (_gate)
        {
            var path = _outputPath;
            _captureTask = null;
            IsRecording = false;
            return _captureError is not null
                ? PlatformResult<string>.Failure(_captureError.Code, _captureError.Message)
                : path is null
                    ? PlatformResult<string>.Failure("audio_output_missing", "The recording output path is unavailable.")
                    : PlatformResult<string>.Success(path);
        }
    }

    /// <summary>
    /// The connected microphones may have changed. PulseAudio moves the stream of an unplugged microphone
    /// to its default source, which can be a sink monitor, so the recorder looks for itself. Runs pactl.
    /// </summary>
    public void CheckMicrophone()
    {
        if (_failover is { } failover && IsRecording && _microphoneId is { } id && !failover.IsConnected(id))
            _removedMicrophoneId = id;
    }

    private void CaptureLoop()
    {
        // The record fragsize makes the server deliver every ~20 ms; reading one fragment per call
        // keeps Stop()'s wait on the in-flight read to about one fragment rather than several.
        var failures = 0;
        var quiet = NeverStarted;
        var lastAudio = Environment.TickCount64;
        var stopBy = 0L;
        try
        {
            while (true)
            {
                var stopping = _stopRequested;
                // A stop takes what waits and the fragment in flight, and does not follow a live stream.
                if (stopping && stopBy == 0) stopBy = Environment.TickCount64 + 40;
                var wait = stopping ? Math.Max(0, stopBy - Environment.TickCount64) : 50;
                if (!_feed!.TryTake(TimeSpan.FromMilliseconds(wait), out var item))
                {
                    if (stopping) break;
                    if (_removedMicrophoneId is { } gone && gone == _microphoneId)
                    {
                        if (!Reopen(ref failures)) break;
                        (quiet, lastAudio) = (Stalled, Environment.TickCount64);
                    }
                    else if (_failover is not null && Environment.TickCount64 - lastAudio > quiet.TotalMilliseconds)
                    {
                        _failover.Avoid(_microphoneId);
                        if (!Reopen(ref failures)) break;
                        (quiet, lastAudio) = (Stalled, Environment.TickCount64);
                    }
                    continue;
                }

                if (item.Audio is { } audio)
                {
                    // A stream that was moved off its unplugged microphone still delivers.
                    if (_removedMicrophoneId is { } gone && gone == _microphoneId && !stopping)
                    {
                        if (!Reopen(ref failures)) break;
                        (quiet, lastAudio) = (Stalled, Environment.TickCount64);
                        continue;
                    }
                    Write(audio);
                    RaiseAudioLevel(CalculateLevel(audio));
                    RaiseBlockPeak(AudioBlockPeak.Pcm16Dbfs(audio));
                    if (failures > 0) _failover?.Reset();
                    failures = 0;
                    (quiet, lastAudio) = (Stalled, Environment.TickCount64);
                    continue;
                }

                if (item.Error is null) break;
                if (_failover is null)
                {
                    _captureError = item.Error;
                    break;
                }
                if (stopping || !Reopen(ref failures)) break;
                (quiet, lastAudio) = (Stalled, Environment.TickCount64);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            _captureError = new PlatformError(WriteFailedCode, "The recording could not be written to disk.");
        }
        finally
        {
            _feed?.Close(TimeSpan.FromMilliseconds(250));
            _feed = null;
            try
            {
                if (_output is not null && _format is not null)
                {
                    WaveFile.WriteHeader(_output, _format, Interlocked.Read(ref _dataBytes));
                    _output.Flush(flushToDisk: true);
                }
            }
            catch (Exception exception) when (exception is IOException or OverflowException)
            {
                _captureError ??= new PlatformError("audio_finalize_failed", "The recording file could not be finalized.");
            }
            finally
            {
                SafeDispose(ref _output);
                IsRecording = false;
            }
        }
        if (_captureError is { } error && !_stopRequested) RaiseCaptureLost(error);
    }

    private void Write(byte[] audio)
    {
        _output!.Write(audio, 0, audio.Length);
        Interlocked.Add(ref _dataBytes, audio.Length);
    }

    /// <summary>Starts another microphone into the same file. False when the capture is lost for good, or
    /// the recording is being stopped.</summary>
    private bool Reopen(ref int failures)
    {
        if (++failures > MaximumFailures)
        {
            _captureError = new PlatformError(MicrophoneLostCode, "No microphone is available.");
            return false;
        }
        _feed!.Close(TimeSpan.Zero);
        // The first try is at once, so a dictation loses as little as possible.
        for (var waited = failures == 1 ? RetryDelay : TimeSpan.Zero; waited < RetryDelay; waited += TimeSpan.FromMilliseconds(20))
        {
            if (_stopRequested) return true;
            Thread.Sleep(20);
        }
        _removedMicrophoneId = null;
        var attempt = ++_attempt;
        _feed = new PulseCaptureFeed(
            () => _failover!.Open(_api, _options!, device => OnReopened(attempt, device)), _format!.FragmentBytes);
        return true;
    }

    private void OnReopened(int attempt, AudioInputDevice device)
    {
        // An open that hung until after the next try is not the microphone in use.
        if (attempt != _attempt) return;
        var replaced = _microphoneId != device.Id;
        _microphoneId = device.Id;
        if (!replaced) return;
        foreach (EventHandler<AudioInputDevice> handler in MicrophoneReplaced?.GetInvocationList() ?? [])
            try { handler(this, device); } catch { }
    }

    private void RaiseCaptureLost(PlatformError error)
    {
        foreach (EventHandler<PlatformError> handler in CaptureLost?.GetInvocationList() ?? [])
            try { handler(this, error); } catch { }
    }

    private void RaiseAudioLevel(float level)
    {
        var handlers = AudioLevelChanged;
        if (handlers is null) return;
        foreach (EventHandler<float> handler in handlers.GetInvocationList())
        {
            try { handler(this, level); } catch { }
        }
    }

    private void RaiseBlockPeak(double peakDbfs)
    {
        var handlers = BlockPeakDbfs;
        if (handlers is null) return;
        foreach (EventHandler<double> handler in handlers.GetInvocationList())
        {
            try { handler(this, peakDbfs); } catch { }
        }
    }

    // Shared with PulseStreamingAudioCapture. Widen to int: Math.Abs(short.MinValue) throws.
    internal static float CalculateLevel(ReadOnlySpan<byte> pcm)
    {
        long sum = 0;
        var samples = pcm.Length / 2;
        for (var index = 0; index < samples * 2; index += 2)
        {
            var sample = (short)(pcm[index] | pcm[index + 1] << 8);
            sum += Math.Abs((int)sample);
        }
        return samples == 0 ? 0 : Math.Clamp((float)sum / samples / short.MaxValue, 0, 1);
    }

    private static void SafeDispose<T>(ref T? value) where T : class, IDisposable
    {
        var current = Interlocked.Exchange(ref value, null);
        try { current?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        if (IsRecording || _captureTask is not null) Stop();
        SafeDispose(ref _output);
        GC.SuppressFinalize(this);
    }
}
