using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using HyperWhisper.Data.Entities;
using HyperWhisper.Platform.Abstractions.Audio;
using HyperWhisper.Localization;
using HyperWhisper.Models;

namespace HyperWhisper.Services;

/// <summary>
/// Service for recording audio from a microphone.
/// Records in 16kHz mono WAV format as required by Whisper.
/// </summary>
public class AudioRecorderService : IDisposable, IDictationRecorder
{
    private WaveInEvent? _waveIn;
    private WaveFileWriter? _writer;
    private readonly object _writerLock = new();
    private string? _tempFilePath;
    private readonly System.Diagnostics.Stopwatch _stopwatch = new();

    // PCM bytes handed to _writer for the current recording. Guarded by
    // _writerLock, so a buffer counts only if it reached the file.
    private long _capturedBytes;

    /// <summary>
    /// Bytes per frame of the recording format below (16-bit mono).
    /// </summary>
    internal const int RecordingBlockAlign = 2;

    // Mic volume boost fields
    private const float MicVolumeBoostThreshold = 0.5f;
    private const float MicVolumeBoostTarget = 0.9f;
    private const float MicVolumeTolerance = 0.02f;
    private const float MicVolumeRestoreTolerance = 0.08f;
    private float? _originalMicVolume;
    private MMDevice? _captureDevice;

    // Envelope follower state for audio level visualization
    private float _displayedLevel;

    /// <summary>True for the onboarding recorder, whose audio never reaches History.</summary>
    internal bool IsOnboarding { get; init; }

    /// <summary>
    /// Whether recording is currently in progress.
    /// </summary>
    public bool IsRecording { get; private set; }

    /// <summary>
    /// Current recording duration.
    /// </summary>
    public TimeSpan Duration => _stopwatch.Elapsed;

    /// <summary>
    /// Event raised when audio level changes (0.0 to 1.0).
    /// </summary>
    public event Action<float>? AudioLevelChanged;

    /// <summary>
    /// Each captured buffer's PEAK in dBFS, read from the raw 16-bit samples
    /// (#2411). Raised on the NAudio capture thread. Not derived from
    /// <see cref="AudioLevelChanged"/>, which is smoothed and perceptual.
    /// </summary>
    public event Action<double>? BlockPeakDbfs;

    /// <summary>
    /// PCM bytes the capture device delivered to the last recording's file,
    /// final once <see cref="StopRecording"/> has returned. Zero means the
    /// WAV is a bare header (issue #750).
    /// </summary>
    public long CapturedAudioBytes
    {
        get { lock (_writerLock) return _capturedBytes; }
    }

    /// <summary>
    /// True when a recording holds no whole audio frame, so there is nothing to
    /// transcribe. A recording with one frame or more is never empty, however
    /// short: the check is "the device sent nothing", not "the clip is short".
    /// </summary>
    public static bool IsEmptyCapture(long capturedBytes) => capturedBytes < RecordingBlockAlign;

    /// <summary>
    /// Starts recording audio from the specified device.
    /// </summary>
    /// <param name="deviceNumber">The device number to record from (from AudioDeviceService).</param>
    public void StartRecording(int deviceNumber)
    {
        if (IsRecording) return;

        _displayedLevel = 0f;

        try
        {
            LoggingService.Info($"AudioRecorderService: Starting recording on device #{deviceNumber}");
            // Create temp file for recording
            _tempFilePath = null; // NewPath can throw, and the catch below deletes this path
            _tempFilePath = InterruptedRecordingFiles.NewPath(IsOnboarding);

            // Configure recording: 16kHz mono 16-bit PCM (required by Whisper)
            _waveIn = new WaveInEvent
            {
                DeviceNumber = deviceNumber,
                WaveFormat = new WaveFormat(16000, 16, 1),
                BufferMilliseconds = 100
            };

            lock (_writerLock)
            {
                _writer = new WaveFileWriter(_tempFilePath, _waveIn.WaveFormat);
                _capturedBytes = 0;
            }

            _waveIn.DataAvailable += OnDataAvailable;
            _waveIn.RecordingStopped += OnRecordingStopped;

            _waveIn.StartRecording();
            _stopwatch.Restart();
            IsRecording = true;
        }
        catch
        {
            var failedTempPath = _tempFilePath;
            _stopwatch.Reset();
            CleanupRecording();

            if (!string.IsNullOrEmpty(failedTempPath) && File.Exists(failedTempPath))
            {
                try
                {
                    File.Delete(failedTempPath);
                }
                catch (Exception ex)
                {
                    LoggingService.Debug($"AudioRecorderService: Failed to delete temp file after start failure - {ex.Message}");
                }
            }

            _tempFilePath = null;
            throw;
        }
    }

    /// <summary>
    /// Stops recording and returns the path to the recorded WAV file.
    ///
    /// CRITICAL: The WaveFileWriter is disposed synchronously BEFORE returning.
    /// This ensures the file is fully written and the lock is released,
    /// so the caller can immediately move/copy the file.
    ///
    /// Previously, this was async via OnRecordingStopped callback, causing
    /// a race condition where HistoryService.SaveAudioFile() would try to
    /// move the file while it was still locked by the writer.
    ///
    /// RESULT PATTERN: Returns Result<string> to force callers to handle both
    /// success (audio file path) and failure (not recording) cases explicitly.
    /// This prevents silent failures where null paths are not checked.
    /// </summary>
    public Result<string> StopRecording()
    {
        // GUARD CLAUSE: Check if recording is in progress
        if (!IsRecording)
        {
            LoggingService.Debug("AudioRecorderService: StopRecording called but not recording");
            return Result<string>.Failure(Loc.S("audio.error.notRecording"));
        }

        // GUARD CLAUSE: Verify temp file path exists
        if (string.IsNullOrEmpty(_tempFilePath))
        {
            LoggingService.Error("AudioRecorderService: StopRecording - temp file path is null/empty");
            IsRecording = false;
            return Result<string>.Failure(Loc.S("audio.error.recordingPathNotSet"));
        }

        _stopwatch.Stop();
        IsRecording = false;
        LoggingService.Info($"AudioRecorderService: StopRecording (duration={_stopwatch.Elapsed.TotalSeconds:F2}s, file={LoggingService.DescribePath(_tempFilePath)})");

        try
        {
            // CRITICAL: Dispose writer synchronously BEFORE returning
            // This ensures the file is fully written and released
            // The previous async approach caused race conditions
            //
            // THREAD SAFETY: _writerLock makes dispose mutually exclusive with
            // OnDataAvailable's Write on the NAudio capture thread, which can
            // still fire until RecordingStopped. Without it, a late buffer can
            // hit the disposed writer (ObjectDisposedException) or interleave
            // with the WAV header finalization and corrupt the file.
            lock (_writerLock)
            {
                _writer?.Dispose();
                _writer = null;
            }

            // Stop the recording device - this will still fire OnRecordingStopped
            // asynchronously, but the callback will just clean up _waveIn
            _waveIn?.StopRecording();

            // SUCCESS: Return the path to the completed WAV file
            // The file is now fully written and the lock is released
            return Result<string>.Success(_tempFilePath);
        }
        catch (Exception ex)
        {
            // FAILURE HANDLING: Log exception and return failure result
            // Cleanup will still happen via OnRecordingStopped callback
            LoggingService.Error("AudioRecorderService: Error stopping recording", ex);
            return Result<string>.Failure(Loc.S("audio.error.stopRecordingFailed"), ex);
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        // Write audio data to file
        // THREAD SAFETY: runs on the NAudio capture thread; _writerLock prevents
        // racing StopRecording()/CleanupRecording() disposing the writer
        lock (_writerLock)
        {
            if (_writer != null && e.BytesRecorded > 0)
            {
                _writer.Write(e.Buffer, 0, e.BytesRecorded);
                _capturedBytes += e.BytesRecorded;
            }
        }

        // RMS -> dB -> fast-attack / slow-decay envelope, shared with the
        // onboarding and Settings "Test" meters so they all move the same way.
        _displayedLevel = AudioLevelMath.NextLevel(e.Buffer, e.BytesRecorded, _displayedLevel);

        AudioLevelChanged?.Invoke(_displayedLevel);

        if (e.BytesRecorded > 0)
            RaiseBlockPeak(AudioBlockPeak.Pcm16Dbfs(e.Buffer.AsSpan(0, e.BytesRecorded)));
    }

    // One bad subscriber must not break the others or the NAudio capture thread (app/windows/CLAUDE.md).
    private void RaiseBlockPeak(double peakDbfs)
    {
        if (BlockPeakDbfs is not { } handlers)
            return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<double>)handler)(peakDbfs);
            }
            catch (Exception ex)
            {
                LoggingService.Warn($"{nameof(BlockPeakDbfs)} subscriber failed - {ex.Message}");
            }
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        CleanupRecording();
    }

    private void CleanupRecording()
    {
        IsRecording = false;
        _displayedLevel = 0f;

        // Writer is now disposed in StopRecording() synchronously,
        // but check anyway for safety
        lock (_writerLock)
        {
            _writer?.Dispose();
            _writer = null;
        }

        if (_waveIn != null)
        {
            _waveIn.DataAvailable -= OnDataAvailable;
            _waveIn.RecordingStopped -= OnRecordingStopped;
            _waveIn.Dispose();
            _waveIn = null;
        }
    }

    /// <summary>
    /// Resolves the Core Audio (MMDevice) capture endpoint that corresponds to a
    /// NAudio WaveIn index, so volume boost/restore (and mic volume reads) act on
    /// the device actually being recorded rather than a different mic entirely.
    ///
    /// PRIMARY STRATEGY - ordinal position:
    /// Legacy WinMM (<c>waveInGetNumDevs</c>/<c>waveInGetDevCaps</c>, which NAudio's
    /// <c>WaveIn</c> wraps) enumerates active capture devices in the same relative
    /// order as the modern Core Audio active-endpoint list on Windows Vista+, since
    /// both ultimately come from the same device topology. So the Nth WaveIn device
    /// is normally the Nth entry of <c>EnumerateAudioEndPoints(Capture, Active)</c>.
    /// This avoids the previous name-matching bug: NAudio's
    /// <c>WaveIn.GetCapabilities(n).ProductName</c> is truncated to 31 characters
    /// (the MME WAVEINCAPS limit) and isn't guaranteed to share a common prefix
    /// with the Core Audio <c>FriendlyName</c> at all (driver-dependent formatting,
    /// e.g. "Microphone (Realtek(R) Audio)" vs "Realtek(R) Audio") - when it didn't
    /// match, this method silently fell back to the *default communications
    /// device*, which may be a completely different physical mic than the one the
    /// user selected and is actually recording. That meant volume boost could be
    /// applied to the wrong device while the real (quiet/muted) capture device was
    /// left untouched, producing near-silent recordings that surface as no-speech.
    ///
    /// FALLBACK - truncated-name prefix match:
    /// Used only if the ordinal position is out of range for the Core Audio list
    /// (e.g. list sizes momentarily diverge across the two APIs). Kept as a
    /// best-effort secondary signal rather than removed outright.
    ///
    /// A <paramref name="deviceNumber"/> of -1 is NAudio's "default device"
    /// sentinel; when both strategies fail we fall back to the default comms
    /// endpoint so the feature degrades gracefully instead of throwing.
    /// </summary>
    private static MMDevice ResolveCaptureDevice(MMDeviceEnumerator enumerator, int deviceNumber)
    {
        if (deviceNumber < 0 || deviceNumber >= WaveIn.DeviceCount)
            return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);

        string targetName;
        try
        {
            targetName = WaveIn.GetCapabilities(deviceNumber).ProductName;
        }
        catch (Exception ex)
        {
            LoggingService.Debug($"AudioRecorderService: Failed to read capabilities for device #{deviceNumber}, using default endpoint - {ex.Message}");
            return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
        }

        List<MMDevice> activeEndpoints;
        try
        {
            activeEndpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).ToList();
        }
        catch (Exception ex)
        {
            LoggingService.Debug($"AudioRecorderService: Failed to enumerate capture endpoints for device #{deviceNumber}, using default endpoint - {ex.Message}");
            return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
        }

        var disposed = new bool[activeEndpoints.Count];
        void DisposeUnused(MMDevice? keep)
        {
            for (var i = 0; i < activeEndpoints.Count; i++)
            {
                if (disposed[i] || ReferenceEquals(activeEndpoints[i], keep))
                    continue;
                DisposeCaptureDevice(activeEndpoints[i], "capture endpoint");
                disposed[i] = true;
            }
        }

        try
        {
            if (deviceNumber < activeEndpoints.Count)
            {
                var ordinalMatch = activeEndpoints[deviceNumber];

                if (!string.IsNullOrEmpty(targetName) &&
                    !GetFriendlyName(ordinalMatch).StartsWith(targetName, StringComparison.OrdinalIgnoreCase))
                {
                    // Names don't line up - still trust the ordinal position (it's the
                    // more reliable signal) but log it so name-format drift is visible.
                    LoggingService.Debug(
                        $"AudioRecorderService: Ordinal-resolved capture endpoint '{GetFriendlyName(ordinalMatch)}' " +
                        $"doesn't prefix-match WaveIn device #{deviceNumber} name '{targetName}'; using it anyway");
                }

                DisposeUnused(ordinalMatch);
                return ordinalMatch;
            }

            LoggingService.Debug(
                $"AudioRecorderService: WaveIn device #{deviceNumber} has no matching ordinal Core Audio " +
                $"endpoint ({activeEndpoints.Count} active); falling back to truncated-name matching");

            MMDevice? nameMatch = null;
            var ambiguous = false;
            foreach (var device in activeEndpoints)
            {
                if (string.IsNullOrEmpty(targetName) ||
                    !GetFriendlyName(device).StartsWith(targetName, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (nameMatch != null)
                {
                    LoggingService.Debug($"AudioRecorderService: Multiple capture endpoints match truncated device name '{targetName}', using default endpoint");
                    ambiguous = true;
                    nameMatch = null;
                    break;
                }

                nameMatch = device;
            }

            if (ambiguous)
            {
                DisposeUnused(null);
                return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            }

            if (nameMatch != null)
            {
                DisposeUnused(nameMatch);
                return nameMatch;
            }
        }
        catch (Exception ex)
        {
            LoggingService.Debug($"AudioRecorderService: Failed to resolve capture endpoint for device #{deviceNumber}, using default endpoint - {ex.Message}");
        }

        // No reliable match (e.g. two mics share a truncated name) or an
        // exception during resolution; release everything and fall back
        // to the default comms endpoint rather than guessing.
        DisposeUnused(null);
        return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
    }

    /// <summary>
    /// The endpoint's Core Audio <c>FriendlyName</c>, from
    /// <see cref="CaptureDeviceNameCache"/> when this endpoint ID was read before.
    /// A <c>FriendlyName</c> read is a ~50 ms property-store call, and the
    /// dictation start runs on the UI thread (#980).
    ///
    /// Only the cache is new: a failed name read still throws, exactly as the
    /// direct property read did. If the endpoint ID itself cannot be read, the
    /// name is read directly and not cached.
    /// </summary>
    private static string GetFriendlyName(MMDevice device)
    {
        string? endpointId;
        try
        {
            endpointId = device.ID;
        }
        catch (Exception ex)
        {
            LoggingService.Debug($"AudioRecorderService: Failed to read capture endpoint ID, reading its name uncached - {ex.Message}");
            endpointId = null;
        }

        return CaptureDeviceNameCache.Shared.GetOrRead(endpointId, () => device.FriendlyName);
    }

    private static void DisposeCaptureDevice(MMDevice? device, string context)
    {
        if (device == null)
            return;

        try
        {
            device.Dispose();
        }
        catch (Exception ex)
        {
            LoggingService.Debug($"AudioRecorderService: Failed to dispose {context} - {ex.Message}");
        }
    }

    /// <summary>
    /// Boosts the selected capture device volume to 90% when the current level is low.
    /// Saves the original level so it can be restored later if HyperWhisper changed it.
    /// Non-fatal: failure is logged but does not prevent recording.
    /// </summary>
    /// <param name="deviceNumber">The NAudio WaveIn index of the device being recorded (-1 = system default).</param>
    public void BoostMicVolume(int deviceNumber)
    {
        // Runs on the UI thread before the mic opens (#980): log its cost so a
        // run on the PC can read it.
        var timer = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            _captureDevice = ResolveCaptureDevice(enumerator, deviceNumber);
            var currentVolume = _captureDevice.AudioEndpointVolume.MasterVolumeLevelScalar;

            if (currentVolume >= MicVolumeBoostThreshold)
            {
                LoggingService.Debug($"AudioRecorderService: Mic volume already healthy ({currentVolume:P0}); skipping boost to avoid Windows volume OSD (device: {GetFriendlyName(_captureDevice)})");
                _captureDevice.Dispose();
                _captureDevice = null;
                _originalMicVolume = null;
                return;
            }

            if (Math.Abs(currentVolume - MicVolumeBoostTarget) <= MicVolumeTolerance)
            {
                LoggingService.Debug($"AudioRecorderService: Mic volume already near target ({currentVolume:P0}); skipping boost (device: {GetFriendlyName(_captureDevice)})");
                _captureDevice.Dispose();
                _captureDevice = null;
                _originalMicVolume = null;
                return;
            }

            _originalMicVolume = currentVolume;
            LoggingService.Info($"AudioRecorderService: Boosting low mic volume from {_originalMicVolume:P0} to {MicVolumeBoostTarget:P0} (device: {GetFriendlyName(_captureDevice)})");
            _captureDevice.AudioEndpointVolume.MasterVolumeLevelScalar = MicVolumeBoostTarget;
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"AudioRecorderService: Failed to boost mic volume - {ex.Message}");
            _originalMicVolume = null;
            _captureDevice?.Dispose();
            _captureDevice = null;
        }
        finally
        {
            LoggingService.Debug($"AudioRecorderService: BoostMicVolume took {timer.Elapsed.TotalMilliseconds:F1} ms (device #{deviceNumber})");
        }
    }

    /// <summary>
    /// Restores the mic volume to the level saved by BoostMicVolume() if it still
    /// looks like HyperWhisper owns the temporary boost.
    /// Safe to call even if BoostMicVolume() was never called or failed.
    /// </summary>
    public void RestoreMicVolume()
    {
        try
        {
            if (_originalMicVolume.HasValue && _captureDevice != null)
            {
                var currentVolume = _captureDevice.AudioEndpointVolume.MasterVolumeLevelScalar;
                if (Math.Abs(currentVolume - MicVolumeBoostTarget) > MicVolumeRestoreTolerance)
                {
                    LoggingService.Info($"AudioRecorderService: Skipping mic volume restore because the current level changed to {currentVolume:P0} during recording");
                    return;
                }

                LoggingService.Info($"AudioRecorderService: Restoring mic volume to {_originalMicVolume:P0}");
                _captureDevice.AudioEndpointVolume.MasterVolumeLevelScalar = _originalMicVolume.Value;
            }
        }
        catch (Exception ex)
        {
            // Device may have been disconnected during recording
            LoggingService.Warn($"AudioRecorderService: Failed to restore mic volume - {ex.Message}");
        }
        finally
        {
            _captureDevice?.Dispose();
            _captureDevice = null;
            _originalMicVolume = null;
        }
    }

    /// <summary>
    /// Reads the current volume and name of the selected capture device.
    /// Returns null if the device cannot be accessed.
    /// </summary>
    /// <param name="deviceNumber">The NAudio WaveIn index of the selected device (-1 = system default).</param>
    public (float volume, string deviceName)? ReadMicVolume(int deviceNumber)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = ResolveCaptureDevice(enumerator, deviceNumber);
            return (device.AudioEndpointVolume.MasterVolumeLevelScalar, GetFriendlyName(device));
        }
        catch (Exception ex)
        {
            LoggingService.Debug($"AudioRecorderService: Failed to read mic volume - {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The user cancelled, but <see cref="StopRecording"/> failed with an exception, so the
    /// caller has no path to delete. Only for that case: the path is the last recording's.
    /// </summary>
    internal void DiscardFailedStop()
    {
        if (!IsRecording && _tempFilePath is { } path)
            InterruptedRecordingFiles.Discard(path);
    }

    public void Dispose()
    {
        // Still recording means the app is quitting: the next start puts it in History.
        if (StopRecording() is { IsSuccess: true, Value: { } path })
            InterruptedRecordingFiles.MarkInterrupted(path);
        CleanupRecording();
        _captureDevice?.Dispose();
        _captureDevice = null;
    }
}
