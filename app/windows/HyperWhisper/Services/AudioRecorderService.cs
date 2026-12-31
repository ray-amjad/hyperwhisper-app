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
///
/// MICROPHONE REMOVED MID-RECORDING (macOS #2284, DeviceAudioRecorder.swift). When
/// the device being recorded goes away, capture reopens into the same WAV: the
/// chosen microphone if it is back, else the automatic pick. Two signals start
/// that, because NAudio's WaveInEvent has no removal event of its own: its capture
/// thread ends with an exception only if WinMM signals it and then refuses a
/// buffer; otherwise it waits forever. So the recorder also checks the active
/// endpoint on every device change. When <see cref="MaxRestartFailures"/> restarts
/// in a row deliver no audio, the capture is lost: <see cref="CaptureLost"/> is
/// raised once and <see cref="StopRecording"/> still returns the audio so far.
///
/// THREADS. <see cref="_writerLock"/> guards all recording state and is never held
/// across a NAudio, COM or subscriber call. Every callback names its capture, so a
/// late one from a replaced capture changes nothing.
/// </summary>
public class AudioRecorderService : IDisposable, IDictationRecorder
{
    /// <summary>Restarts in a row without audio before the capture is lost, as on macOS.</summary>
    internal const int MaxRestartFailures = 3;

    private readonly ICaptureHardware _hardware;
    private readonly TimeSpan _restartRetryDelay;

    private IWaveIn? _waveIn;
    private WaveFileWriter? _writer;
    private readonly object _writerLock = new();
    private string? _tempFilePath;
    private readonly System.Diagnostics.Stopwatch _stopwatch = new();

    // PCM bytes handed to _writer for the current recording. Guarded by
    // _writerLock, so a buffer counts only if it reached the file.
    private long _capturedBytes;

    // Guarded by _writerLock. _session changes on every start and stop, so a restart
    // that outlives its recording can tell.
    private int _session;
    private bool _restarting;
    private int _restartFailures;
    private bool _captureLost;
    private (string? Name, string? EndpointId) _startedDevice;
    private (string? Name, string? EndpointId) _activeDevice;

    /// <summary>
    /// Bytes per frame of the recording format below (16-bit mono).
    /// </summary>
    internal const int RecordingBlockAlign = 2;

    // Mic volume boost fields
    private const float MicVolumeBoostThreshold = 0.5f;
    private const float MicVolumeBoostTarget = 0.9f;
    private const float MicVolumeRestoreTolerance = 0.08f;

    // Endpoints boosted for this recording and the level each had. IDs, not MMDevice
    // objects: a fallback boosts on a background thread, and the restore runs on the UI
    // thread. _volumeLock may be taken before _writerLock, never after it.
    private readonly object _volumeLock = new();
    private readonly List<(string EndpointId, float Original)> _boosted = new();
    private bool _boostRequested;

    // Envelope follower state for audio level visualization
    private float _displayedLevel;

    /// <summary>True for the onboarding recorder, whose audio never reaches History.</summary>
    internal bool IsOnboarding { get; init; }

    public AudioRecorderService(AudioDeviceService devices)
        : this(new WindowsCaptureHardware(devices), TimeSpan.FromMilliseconds(500)) { }

    /// <summary>Test seam: a fake microphone set and a short retry delay.</summary>
    internal AudioRecorderService(ICaptureHardware hardware, TimeSpan restartRetryDelay)
    {
        _hardware = hardware;
        _restartRetryDelay = restartRetryDelay;
        _hardware.DevicesChanged += OnDevicesChanged;
    }

    /// <summary>
    /// The user's saved microphone, by name, or null when following the default. A
    /// restart prefers it: it may have been unplugged when the recording started.
    /// </summary>
    internal Func<string?>? SavedMicrophoneName { get; set; }

    /// <summary>
    /// Capture stopped on its own and no input could be reopened. Raised once per
    /// recording, on a background thread, never after <see cref="StopRecording"/>.
    /// The owner must call <see cref="StopRecording"/> to end the recording.
    /// </summary>
    public event Action? CaptureLost;

    /// <summary>True from the loss until <see cref="StopRecording"/>, so a late event can be told apart.</summary>
    public bool IsCaptureLost
    {
        get { lock (_writerLock) return _captureLost; }
    }

    /// <summary>
    /// Whether a recording is open: from <see cref="StartRecording"/> until
    /// <see cref="StopRecording"/>, also while a lost device is being replaced.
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

            var capture = OpenCapture(deviceNumber);
            var device = _hardware.Identify(deviceNumber);

            lock (_writerLock)
            {
                _writer = new WaveFileWriter(_tempFilePath, capture.WaveFormat);
                _capturedBytes = 0;
                _waveIn = capture;
                _session++;
                _restarting = false;
                _restartFailures = 0;
                _captureLost = false;
                _startedDevice = _activeDevice = device;
                // Before the capture runs: a device that dies at once is already a loss.
                IsRecording = true;
            }

            _stopwatch.Restart();
            capture.StartRecording();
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

        IWaveIn? capture;
        lock (_writerLock)
        {
            capture = _waveIn;
            _waveIn = null;
            _session++;
            _restarting = false;
            _captureLost = false;
            IsRecording = false;
            _displayedLevel = 0f;
        }
        _stopwatch.Stop();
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
            CloseWriter();

            // SUCCESS: Return the path to the completed WAV file
            // The file is now fully written and the lock is released
            return Result<string>.Success(_tempFilePath);
        }
        catch (Exception ex)
        {
            // FAILURE HANDLING: Log exception and return failure result
            LoggingService.Error("AudioRecorderService: Error stopping recording", ex);
            return Result<string>.Failure(Loc.S("audio.error.stopRecordingFailed"), ex);
        }
        finally
        {
            // Its own failure (a microphone pulled a moment ago) must not cost the audio.
            if (capture != null)
                ReleaseCapture(capture);
        }
    }

    private void CloseWriter()
    {
        lock (_writerLock)
        {
            var writer = _writer;
            _writer = null;
            writer?.Dispose();
        }
    }

    private IWaveIn OpenCapture(int deviceNumber)
    {
        var capture = _hardware.Open(deviceNumber);
        capture.DataAvailable += OnDataAvailable;
        capture.RecordingStopped += OnRecordingStopped;
        return capture;
    }

    /// <summary>
    /// Stops a capture that is no longer <see cref="_waveIn"/>. NAudio then raises
    /// RecordingStopped, whose handler disposes it.
    /// </summary>
    private void ReleaseCapture(IWaveIn capture)
    {
        try
        {
            capture.StopRecording();
        }
        catch (Exception ex)
        {
            // WinMM can refuse calls on a removed device. Dispose would make the same
            // call and fail the same way, so only the callback can still clean up.
            LoggingService.Debug($"AudioRecorderService: Stopping a capture failed - {ex.Message}");
        }
    }

    private void DisposeCapture(IWaveIn capture)
    {
        capture.DataAvailable -= OnDataAvailable;
        capture.RecordingStopped -= OnRecordingStopped;
        try
        {
            capture.Dispose();
        }
        catch (Exception ex)
        {
            LoggingService.Debug($"AudioRecorderService: Disposing a capture failed - {ex.Message}");
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        // Write audio data to file
        // THREAD SAFETY: runs on the NAudio capture thread; _writerLock prevents
        // racing StopRecording() disposing the writer
        lock (_writerLock)
        {
            if (!ReferenceEquals(sender, _waveIn))
                return;

            if (_writer != null && e.BytesRecorded > 0)
            {
                _writer.Write(e.Buffer, 0, e.BytesRecorded);
                _capturedBytes += e.BytesRecorded;
                _restartFailures = 0;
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

    /// <summary>
    /// NAudio's capture thread ended: the last act of a capture we stopped, or the
    /// active one failing. Runs on that thread, or posted to the UI thread for a
    /// capture that was created there.
    /// </summary>
    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (sender is not IWaveIn capture)
            return;

        if (DetachForRestart(capture))
            LoggingService.Warn($"AudioRecorderService: Capture stopped mid-recording - {e.Exception?.Message ?? "no error given"}");
        DisposeCapture(capture);
    }

    /// <summary>
    /// Restarts capture when the device being recorded is gone. Another device coming
    /// or going raises the same event and changes nothing.
    /// </summary>
    private void OnDevicesChanged(object? sender, EventArgs e)
    {
        try
        {
            IWaveIn? capture;
            (string? Name, string? EndpointId) device;
            lock (_writerLock)
            {
                capture = _waveIn;
                device = _activeDevice;
            }

            if (capture == null || !IsGone(device) || !DetachForRestart(capture))
                return;

            LoggingService.Warn("AudioRecorderService: The microphone being recorded was removed mid-recording");
            ReleaseCapture(capture);
        }
        catch (Exception ex)
        {
            LoggingService.Error("AudioRecorderService: Handling a device change failed", ex);
        }
    }

    private bool IsGone((string? Name, string? EndpointId) device)
    {
        if (device.EndpointId != null)
            return _hardware.IsEndpointGone(device.EndpointId);

        // Without an endpoint ID only the name is left. A failed list is no evidence.
        return device.Name != null
            && _hardware.GetDevices() is { IsSuccess: true } listed
            && !listed.Value!.Any(d => MicrophoneSelection.NamesMatch(d.Name, device.Name));
    }

    /// <summary>
    /// Takes <paramref name="capture"/> out of the recording and makes sure a restart
    /// runs. False when it was already replaced or stopped, so nothing happened.
    /// </summary>
    private bool DetachForRestart(IWaveIn capture)
    {
        int session;
        lock (_writerLock)
        {
            if (!ReferenceEquals(capture, _waveIn) || !IsRecording)
                return false;

            _waveIn = null;
            if (_restarting)
                return true; // it died while the restart was opening it; that loop goes on

            _restarting = true;
            session = _session;
        }

        // ast-grep-ignore: no-discarded-task-run -- a restart opens devices, so it must not block the UI, timer or NAudio thread that reports the loss; RestartAsync catches and logs everything.
        _ = Task.Run(() => RestartAsync(session));
        return true;
    }

    private async Task RestartAsync(int session)
    {
        try
        {
            while (true)
            {
                int failures;
                lock (_writerLock)
                {
                    if (session != _session)
                        return;

                    failures = _restartFailures;
                    if (failures >= MaxRestartFailures)
                    {
                        _captureLost = true;
                        _restarting = false;
                        _stopwatch.Stop();
                    }
                }

                if (failures >= MaxRestartFailures)
                {
                    LoggingService.Error("AudioRecorderService: No input device could be reopened; the file keeps what was recorded");
                    RaiseCaptureLost();
                    return;
                }

                if (failures > 0)
                    await Task.Delay(_restartRetryDelay).ConfigureAwait(false);

                // Counted now and cleared by the first buffer, so a device that opens
                // and dies without audio uses up the budget too.
                lock (_writerLock)
                {
                    if (session != _session)
                        return;
                    _restartFailures++;
                }

                try
                {
                    if (TryReopen(session))
                        return;
                }
                catch (Exception ex)
                {
                    // Listing the devices failed: one more failed attempt, not the end.
                    LoggingService.Warn($"AudioRecorderService: Restart attempt failed - {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            LoggingService.Error("AudioRecorderService: Restarting capture failed", ex);
        }
    }

    /// <summary>One restart attempt. True when a new capture runs or the recording has ended.</summary>
    private bool TryReopen(int session)
    {
        foreach (var candidate in RestartCandidates())
        {
            IWaveIn? capture = null;
            try
            {
                capture = OpenCapture(candidate.Device.DeviceNumber);
                lock (_writerLock)
                {
                    if (session == _session)
                    {
                        _waveIn = capture;
                        _activeDevice = (candidate.Device.Name, candidate.EndpointId);
                    }
                }
                if (!IsCurrent(capture))
                {
                    DisposeCapture(capture);
                    return true;
                }
                capture.StartRecording();
            }
            catch (Exception ex)
            {
                LoggingService.Warn($"AudioRecorderService: Could not reopen capture on device #{candidate.Device.DeviceNumber} - {ex.Message}");
                if (capture != null)
                {
                    lock (_writerLock)
                    {
                        if (ReferenceEquals(capture, _waveIn))
                            _waveIn = null;
                    }
                    DisposeCapture(capture);
                }
                continue;
            }

            bool kept;
            lock (_writerLock)
            {
                kept = ReferenceEquals(capture, _waveIn);
                if (kept)
                    _restarting = false;
            }

            if (!kept)
            {
                // Stopped, or the device died, while it was starting.
                ReleaseCapture(capture);
                return false;
            }

            LoggingService.Info($"AudioRecorderService: Recording continues on '{candidate.Device.Name}' (#{candidate.Device.DeviceNumber})");
            BoostFallback(session, candidate.EndpointId);
            // A removal between the listing and the open was reported to no capture.
            OnDevicesChanged(this, EventArgs.Empty);
            return true;
        }

        return false;
    }

    private bool IsCurrent(IWaveIn capture)
    {
        lock (_writerLock) return ReferenceEquals(capture, _waveIn);
    }

    /// <summary>
    /// What a restart tries, in order: the saved microphone, the one the recording
    /// started on, the automatic pick. Read fresh each time, because WaveIn numbers
    /// shift, and without endpoints that are gone, which WinMM can still list.
    /// </summary>
    private List<(AudioDeviceService.AudioDevice Device, string? EndpointId)> RestartCandidates()
    {
        var listed = _hardware.GetDevices();
        if (listed.IsFailure)
            return [];

        var live = listed.Value!
            .Select(d => (Device: d, _hardware.Identify(d.DeviceNumber).EndpointId))
            .Where(d => d.EndpointId == null || !_hardware.IsEndpointGone(d.EndpointId))
            .ToList();
        var devices = live.Select(d => d.Device).ToList();

        (string? Name, string? EndpointId) started;
        lock (_writerLock) started = _startedDevice;
        var sameEndpoint = started.EndpointId == null
            ? null
            : live.FirstOrDefault(d => d.EndpointId == started.EndpointId).Device;

        return new[]
            {
                MicrophoneSelection.FindByName(devices, SavedMicrophoneName?.Invoke(), sameEndpoint?.DeviceNumber),
                sameEndpoint ?? MicrophoneSelection.FindByName(devices, started.Name),
                MicrophoneSelection.AutomaticPick(devices, _hardware.GetDefault(devices)),
            }
            .OfType<AudioDeviceService.AudioDevice>()
            .Distinct()
            .Select(pick => live.First(d => d.Device == pick))
            .ToList();
    }

    private void RaiseCaptureLost()
    {
        foreach (var handler in CaptureLost?.GetInvocationList() ?? [])
        {
            try
            {
                ((Action)handler)();
            }
            catch (Exception ex)
            {
                LoggingService.Warn($"{nameof(CaptureLost)} subscriber failed - {ex.Message}");
            }
        }
    }

    /// <summary>Drops a recording whose start failed.</summary>
    private void CleanupRecording()
    {
        IWaveIn? capture;
        lock (_writerLock)
        {
            capture = _waveIn;
            _waveIn = null;
            _session++;
            IsRecording = false;
            _displayedLevel = 0f;
        }

        CloseWriter();
        if (capture != null)
            DisposeCapture(capture);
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
    internal static MMDevice ResolveCaptureDevice(MMDeviceEnumerator enumerator, int deviceNumber)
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
            lock (_volumeLock)
            {
                _boostRequested = true;
                BoostEndpointLocked(_hardware.ResolveVolumeEndpoint(deviceNumber));
            }
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"AudioRecorderService: Failed to boost mic volume - {ex.Message}");
        }
        finally
        {
            LoggingService.Debug($"AudioRecorderService: BoostMicVolume took {timer.Elapsed.TotalMilliseconds:F1} ms (device #{deviceNumber})");
        }
    }

    private void BoostEndpointLocked(string endpointId)
    {
        if (_boosted.Any(b => b.EndpointId == endpointId))
            return;

        var currentVolume = _hardware.GetVolume(endpointId);
        if (currentVolume >= MicVolumeBoostThreshold)
        {
            LoggingService.Debug($"AudioRecorderService: Mic volume already healthy ({currentVolume:P0}); skipping boost to avoid Windows volume OSD (endpoint: {endpointId})");
            return;
        }

        LoggingService.Info($"AudioRecorderService: Boosting low mic volume from {currentVolume:P0} to {MicVolumeBoostTarget:P0} (endpoint: {endpointId})");
        _hardware.SetVolume(endpointId, MicVolumeBoostTarget);
        _boosted.Add((endpointId, currentVolume));
    }

    /// <summary>
    /// The same boost for the device a restart moved to. Its owner restores after
    /// <see cref="StopRecording"/>, so a boost for an ended recording is refused.
    /// </summary>
    private void BoostFallback(int session, string? endpointId)
    {
        if (endpointId == null)
            return;

        try
        {
            lock (_volumeLock)
            {
                bool ended;
                lock (_writerLock) ended = session != _session;
                if (_boostRequested && !ended)
                    BoostEndpointLocked(endpointId);
            }
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"AudioRecorderService: Failed to boost the fallback mic volume - {ex.Message}");
        }
    }

    /// <summary>
    /// Restores every mic volume this recording boosted if it still looks like
    /// HyperWhisper owns the temporary boost.
    /// Safe to call even if BoostMicVolume() was never called or failed.
    /// </summary>
    public void RestoreMicVolume()
    {
        lock (_volumeLock)
        {
            _boostRequested = false;
            foreach (var (endpointId, original) in _boosted)
            {
                try
                {
                    var currentVolume = _hardware.GetVolume(endpointId);
                    if (Math.Abs(currentVolume - MicVolumeBoostTarget) > MicVolumeRestoreTolerance)
                    {
                        LoggingService.Info($"AudioRecorderService: Skipping mic volume restore because the current level changed to {currentVolume:P0} during recording");
                        continue;
                    }

                    LoggingService.Info($"AudioRecorderService: Restoring mic volume to {original:P0}");
                    _hardware.SetVolume(endpointId, original);
                }
                catch (Exception ex)
                {
                    // Device may have been disconnected during recording
                    LoggingService.Warn($"AudioRecorderService: Failed to restore mic volume - {ex.Message}");
                }
            }
            _boosted.Clear();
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
        _hardware.DevicesChanged -= OnDevicesChanged;
        // Still recording means the app is quitting: the next start puts it in History.
        if (StopRecording() is { IsSuccess: true, Value: { } path })
            InterruptedRecordingFiles.MarkInterrupted(path);
    }
}
