using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux.Platform.Desktop;

public enum DesktopShellCapabilityState { Available, Unsupported, Unavailable }
public sealed record DesktopShellCapability(DesktopShellCapabilityState State, string Backend, string Detail);

/// <summary>
/// Content-free commands emitted by the bundled StatusNotifierItem helper.
/// Values are deliberately closed: tray input can never carry transcript text,
/// credentials, paths, device names, or other user-controlled payloads.
/// <see cref="SelectMode"/> and <see cref="SelectMicrophone"/> are raised only with a row
/// taken from the snapshot this process published, and <see cref="TranscribeFile"/> with its mode, too
/// (<see cref="LinuxStatusNotifierItemService.PublishModeMenu"/>,
/// <see cref="LinuxStatusNotifierItemService.PublishMicrophoneMenu"/>):
/// the helper sends back two bounded integers, never a name or an id.
/// </summary>
public enum StatusNotifierAction
{
    StartRecording,
    StopRecording,
    SelectMicrophone,
    SelectMode,
    OpenModes,
    TranscribeFile,
    OpenHistory,
    OpenSettings,
    OpenHelp,
    OpenSupport,
    SendFeedback,
    Show,
    Hide,
    Quit
}

public sealed class StatusNotifierActionEventArgs(
    StatusNotifierAction action, Guid? modeId = null, TrayMicrophoneRow? microphone = null) : EventArgs
{
    public StatusNotifierAction Action { get; } = action;

    /// <summary>The mode a <see cref="StatusNotifierAction.SelectMode"/> or <see cref="StatusNotifierAction.TranscribeFile"/>
    /// click resolved to; null otherwise.</summary>
    public Guid? ModeId { get; } = modeId;

    /// <summary>The row a <see cref="StatusNotifierAction.SelectMicrophone"/> click resolved to; null otherwise.</summary>
    public TrayMicrophoneRow? Microphone { get; } = microphone;
}

internal enum StatusNotifierMessage
{
    Unknown,
    Available,
    Unsupported,
    StartRecording,
    StopRecording,
    SelectMicrophone,
    SelectMode,
    OpenModes,
    TranscribeFile,
    OpenHistory,
    OpenSettings,
    OpenHelp,
    OpenSupport,
    SendFeedback,
    Show,
    Hide,
    Quit
}

/// <summary>
/// Hosts a StatusNotifierItem through a bundled, GI-backed session-D-Bus helper.
/// If no watcher is present (notably stock GNOME), callers receive an honest
/// unsupported state and keep the normal application-window fallback.
/// </summary>
public sealed class LinuxStatusNotifierItemService : IDisposable
{
    internal const int MaximumProtocolLineLength = 64;

    // ACTION|mode-select|<generation>|<index>, and file-mode-select for Transcribe File: canonical decimal only, so there is
    // exactly one spelling of each click and nothing else fits in the token.
    private static readonly Regex ModeSelectToken = new(
        @"\AACTION\|(?:file-)?mode-select\|(0|[1-9][0-9]{0,9})\|(0|[1-9][0-9]?)\z",
        RegexOptions.CultureInvariant);

    // ACTION|microphone-select|<generation>|<index>, spelled the same closed way.
    private static readonly Regex MicrophoneSelectToken = new(
        @"\AACTION\|microphone-select\|(0|[1-9][0-9]{0,9})\|(0|[1-9][0-9]?)\z",
        RegexOptions.CultureInvariant);

    private readonly string? _python;
    private readonly string? _script;
    private readonly object _menuGate = new();
    private Process? _process;
    private CancellationTokenSource? _readerCancellation;
    private TrayModeMenu? _modeMenu;
    private int _modeGeneration;
    private string? _pendingModeLine;
    private TrayMicrophoneMenu? _microphoneMenu;
    private int _microphoneGeneration;
    private string? _pendingMicrophoneLine;
    private string? _statusLine;
    private string? _pendingStatusLine;
    private bool _menuWriterRunning;
    private bool _disposed;

    public LinuxStatusNotifierItemService() : this(
        Injection.CommandClipboardBackend.FindExecutable("python3"), ResolveScript()) { }

    internal LinuxStatusNotifierItemService(string? python, string? script)
    { _python = python; _script = script; }

    /// <summary>Raised for every validated tray command.</summary>
    public event EventHandler<StatusNotifierActionEventArgs>? ActionRequested;

    // Retained for source compatibility with the existing window integration.
    public event EventHandler? ShowRequested;
    public event EventHandler? HideRequested;
    public event EventHandler? QuitRequested;
    public event EventHandler? Unavailable;

    public DesktopShellCapability GetCapability()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")))
            return new(DesktopShellCapabilityState.Unavailable, "status-notifier-none", "A session D-Bus is required.");
        if (_python is null || _script is null || !File.Exists(_script))
            return new(DesktopShellCapabilityState.Unsupported, "status-notifier-none", "The bundled StatusNotifierItem helper is unavailable.");
        return new(DesktopShellCapabilityState.Available, "status-notifier-dbus", "StatusNotifierItem will be registered when the desktop watcher is available.");
    }

    public async Task<PlatformResult> StartAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return PlatformResult.Failure("tray_disposed", "The tray service is disposed.");
        var capability = GetCapability();
        if (capability.State != DesktopShellCapabilityState.Available)
            return PlatformResult.Failure("tray_unavailable", capability.Detail);
        if (_process is { HasExited: false }) return PlatformResult.Success();
        StopHelper();
        try
        {
            var start = new ProcessStartInfo(_python!, _script!)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                CreateNoWindow = true
            };
            _process = Process.Start(start);
            if (_process is null) return PlatformResult.Failure("tray_unavailable", "The StatusNotifierItem helper could not start.");
            // A restarted helper starts with no lists: hand it the current ones.
            // The pipe buffers them until the helper's main loop starts reading.
            // The status comes first: it has the language the lists are shown in.
            QueueStatus();
            QueueModeMenu(advanceGeneration: false);
            QueueMicrophoneMenu(advanceGeneration: false);
            // The caller's token bounds startup only; a disposed startup token
            // must not silently tear down an already registered tray service.
            _readerCancellation = new CancellationTokenSource();
            var ready = new TaskCompletionSource<PlatformResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = ReadActionsAsync(_process, ready, _readerCancellation.Token);
            return await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            StopHelper();
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
        { StopHelper(); return PlatformResult.Failure("tray_unavailable", "The StatusNotifierItem helper is unavailable."); }
    }

    private async Task ReadActionsAsync(Process process, TaskCompletionSource<PlatformResult> ready, CancellationToken token)
    {
        var becameAvailable = false;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var line = await ReadBoundedLineAsync(process.StandardOutput, token).ConfigureAwait(false);
                if (line is null) break;
                var message = ParseMessage(line);
                if (message == StatusNotifierMessage.Available)
                {
                    becameAvailable = true;
                    ready.TrySetResult(PlatformResult.Success());
                }
                else if (message == StatusNotifierMessage.Unsupported)
                {
                    ready.TrySetResult(PlatformResult.Failure("tray_unsupported", "No StatusNotifierItem watcher is available."));
                }
                else if (message is StatusNotifierMessage.SelectMode or StatusNotifierMessage.TranscribeFile)
                {
                    if (TryResolveModeSelection(line, out var modeId)) Dispatch(message, modeId);
                }
                else if (message == StatusNotifierMessage.SelectMicrophone)
                {
                    if (TryResolveMicrophoneSelection(line, out var microphone)) Dispatch(message, microphone: microphone);
                }
                else
                {
                    Dispatch(message);
                }
            }
            ready.TrySetResult(PlatformResult.Failure("tray_unavailable", "The StatusNotifierItem helper stopped."));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch { ready.TrySetResult(PlatformResult.Failure("tray_unavailable", "The StatusNotifierItem helper stopped.")); }
        finally
        {
            if (becameAvailable && !token.IsCancellationRequested) Raise(Unavailable);
        }
    }

    internal void Dispatch(StatusNotifierMessage message, Guid? modeId = null, TrayMicrophoneRow? microphone = null)
    {
        if (!TryGetAction(message, out var action)) return;
        // A row click is only ever raised with a row resolved from our own snapshot.
        if ((action is StatusNotifierAction.SelectMode or StatusNotifierAction.TranscribeFile) != modeId.HasValue) return;
        if ((action == StatusNotifierAction.SelectMicrophone) != microphone is not null) return;
        Raise(ActionRequested, new StatusNotifierActionEventArgs(action, modeId, microphone));
        switch (action)
        {
            case StatusNotifierAction.Show: Raise(ShowRequested); break;
            case StatusNotifierAction.Hide: Raise(HideRequested); break;
            case StatusNotifierAction.Quit: Raise(QuitRequested); break;
        }
    }

    internal static StatusNotifierMessage ParseMessage(string? line)
    {
        if (line is null || line.Length is 0 or > MaximumProtocolLineLength ||
            line.Any(character => char.IsControl(character)))
            return StatusNotifierMessage.Unknown;

        return line switch
        {
            "CAPABILITY|available" => StatusNotifierMessage.Available,
            "CAPABILITY|unsupported" or "CAPABILITY|unavailable" => StatusNotifierMessage.Unsupported,
            "ACTION|record-start" => StatusNotifierMessage.StartRecording,
            "ACTION|record-stop" => StatusNotifierMessage.StopRecording,
            "ACTION|modes" => StatusNotifierMessage.OpenModes,
            _ when ModeSelectToken.IsMatch(line) => line.StartsWith("ACTION|file-", StringComparison.Ordinal)
                ? StatusNotifierMessage.TranscribeFile : StatusNotifierMessage.SelectMode,
            _ when MicrophoneSelectToken.IsMatch(line) => StatusNotifierMessage.SelectMicrophone,
            "ACTION|history" => StatusNotifierMessage.OpenHistory,
            "ACTION|settings" => StatusNotifierMessage.OpenSettings,
            "ACTION|help" => StatusNotifierMessage.OpenHelp,
            "ACTION|support" => StatusNotifierMessage.OpenSupport,
            "ACTION|feedback" => StatusNotifierMessage.SendFeedback,
            "ACTION|show" => StatusNotifierMessage.Show,
            "ACTION|hide" => StatusNotifierMessage.Hide,
            "ACTION|quit" => StatusNotifierMessage.Quit,
            _ when line.StartsWith("CAPABILITY|", StringComparison.Ordinal) => StatusNotifierMessage.Unsupported,
            _ => StatusNotifierMessage.Unknown
        };
    }

    internal static async ValueTask<string?> ReadBoundedLineAsync(TextReader reader, CancellationToken token = default)
    {
        var value = new StringBuilder(MaximumProtocolLineLength);
        var exceeded = false;
        var buffer = new char[1];
        while (true)
        {
            var count = await reader.ReadAsync(buffer, token).ConfigureAwait(false);
            if (count == 0) return value.Length == 0 && !exceeded ? null : exceeded ? string.Empty : value.ToString();
            if (buffer[0] == '\n') return exceeded ? string.Empty : value.ToString();
            if (buffer[0] == '\r') continue;
            if (value.Length < MaximumProtocolLineLength) value.Append(buffer[0]);
            else exceeded = true;
        }
    }

    private static bool TryGetAction(StatusNotifierMessage message, out StatusNotifierAction action)
    {
        action = message switch
        {
            StatusNotifierMessage.StartRecording => StatusNotifierAction.StartRecording,
            StatusNotifierMessage.StopRecording => StatusNotifierAction.StopRecording,
            StatusNotifierMessage.SelectMicrophone => StatusNotifierAction.SelectMicrophone,
            StatusNotifierMessage.SelectMode => StatusNotifierAction.SelectMode,
            StatusNotifierMessage.OpenModes => StatusNotifierAction.OpenModes,
            StatusNotifierMessage.TranscribeFile => StatusNotifierAction.TranscribeFile,
            StatusNotifierMessage.OpenHistory => StatusNotifierAction.OpenHistory,
            StatusNotifierMessage.OpenSettings => StatusNotifierAction.OpenSettings,
            StatusNotifierMessage.OpenHelp => StatusNotifierAction.OpenHelp,
            StatusNotifierMessage.OpenSupport => StatusNotifierAction.OpenSupport,
            StatusNotifierMessage.SendFeedback => StatusNotifierAction.SendFeedback,
            StatusNotifierMessage.Show => StatusNotifierAction.Show,
            StatusNotifierMessage.Hide => StatusNotifierAction.Hide,
            StatusNotifierMessage.Quit => StatusNotifierAction.Quit,
            _ => default
        };
        return message is >= StatusNotifierMessage.StartRecording and <= StatusNotifierMessage.Quit;
    }

    private void Raise(EventHandler? handlers)
    {
        if (handlers is null) return;
        foreach (EventHandler handler in handlers.GetInvocationList())
            try { handler(this, EventArgs.Empty); } catch { }
    }

    private void Raise(EventHandler<StatusNotifierActionEventArgs>? handlers, StatusNotifierActionEventArgs args)
    {
        if (handlers is null) return;
        foreach (EventHandler<StatusNotifierActionEventArgs> handler in handlers.GetInvocationList())
            try { handler(this, args); } catch { }
    }

    /// <summary>
    /// Publishes the tray's Select Mode list. A changed list is a new generation; a click
    /// the helper reports for an older generation, or for an index this snapshot does
    /// not have, is dropped. A list equal to the last one is not sent at all, so an
    /// unrelated republish never re-ids the rows of a menu the user has open. Safe to
    /// call before <see cref="StartAsync"/> and from any thread: the latest snapshot is
    /// kept and re-sent whenever the helper (re)starts.
    /// </summary>
    public void PublishModeMenu(TrayModeMenu menu)
    {
        ArgumentNullException.ThrowIfNull(menu);
        lock (_menuGate)
        {
            if (_disposed) return;
            if (_modeMenu is { } last && last.HasSameContent(menu)) return;
            _modeMenu = menu;
            // Under the same lock, so an old generation never resolves against the new rows.
            QueueModeMenu(advanceGeneration: true);
        }
    }

    /// <summary>Publishes what the app is doing and the tray's language. The same status is not sent twice.</summary>
    public void PublishStatus(TrayStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var line = status.Serialize();
        lock (_menuGate)
        {
            if (_disposed || line == _statusLine) return;
            _statusLine = line;
            QueueStatus();
        }
    }

    private void QueueStatus()
    {
        lock (_menuGate)
        {
            if (_disposed || _statusLine is null) return;
            _pendingStatusLine = _statusLine;
            StartWriterLocked();
        }
    }

    /// <summary>
    /// Publishes the tray's Microphone list, under the same rules as <see cref="PublishModeMenu"/>
    /// and with a generation of its own, so a new microphone list never invalidates a click on
    /// a mode row. The helper hides the submenu until the first list arrives.
    /// </summary>
    public void PublishMicrophoneMenu(TrayMicrophoneMenu menu)
    {
        ArgumentNullException.ThrowIfNull(menu);
        lock (_menuGate)
        {
            if (_disposed) return;
            if (_microphoneMenu is { } last && last.HasSameContent(menu)) return;
            _microphoneMenu = menu;
            QueueMicrophoneMenu(advanceGeneration: true);
        }
    }

    /// <summary>
    /// Resolves an <c>ACTION|mode-select|generation|index</c> token against the last
    /// published snapshot. Only the two integers cross from the helper; the id comes
    /// from our own list.
    /// </summary>
    internal bool TryResolveModeSelection(string? line, out Guid modeId)
    {
        modeId = default;
        if (!TryParseSelection(ModeSelectToken, line, out var generation, out var index)) return false;
        lock (_menuGate)
        {
            if (_modeMenu is not { } menu || !menu.Enabled || generation != _modeGeneration
                || index >= menu.Rows.Count)
                return false;
            modeId = menu.Rows[index].Id;
            return true;
        }
    }

    /// <summary>
    /// Resolves an <c>ACTION|microphone-select|generation|index</c> token against the last
    /// published snapshot. The "(not connected)" row resolves to nothing.
    /// </summary>
    internal bool TryResolveMicrophoneSelection(string? line, out TrayMicrophoneRow? microphone)
    {
        microphone = null;
        if (!TryParseSelection(MicrophoneSelectToken, line, out var generation, out var index)) return false;
        lock (_menuGate)
        {
            if (_microphoneMenu is not { } menu || generation != _microphoneGeneration || !menu.IsSelectable(index))
                return false;
            microphone = menu.Rows[index];
            return true;
        }
    }

    private static bool TryParseSelection(Regex token, string? line, out int generation, out int index)
    {
        generation = index = 0;
        if (line is null || line.Length > MaximumProtocolLineLength) return false;
        var match = token.Match(line);
        return match.Success
            && int.TryParse(match.Groups[1].ValueSpan, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out generation)
            && int.TryParse(match.Groups[2].ValueSpan, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out index);
    }

    /// <summary>The stdin line for one snapshot: a single JSON object. The default
    /// encoder escapes every non-ASCII and control character, so the line is pure
    /// ASCII and no mode name can contain the newline that frames it.</summary>
    internal static string SerializeModeMenu(TrayModeMenu menu, int generation)
    {
        var payload = new Dictionary<string, object>
        {
            ["v"] = 1,
            ["generation"] = generation,
            ["active"] = menu.ActiveIndex,
            ["enabled"] = menu.Enabled,
            ["more"] = menu.HasMore,
            ["modes"] = menu.Rows.Select(row => row.Label).ToArray()
        };
        return JsonSerializer.Serialize(payload);
    }

    /// <summary>As <see cref="SerializeModeMenu"/>, for the Microphone list. Labels only: no
    /// device id is ever sent.</summary>
    internal static string SerializeMicrophoneMenu(TrayMicrophoneMenu menu, int generation)
    {
        var payload = new Dictionary<string, object>
        {
            ["v"] = 1,
            ["menu"] = "microphones",
            ["generation"] = generation,
            ["active"] = menu.ActiveIndex,
            ["enabled"] = menu.Enabled,
            ["missing"] = menu.HasMissingDevice,
            ["rows"] = menu.Rows.Select(row => row.Label).ToArray()
        };
        return JsonSerializer.Serialize(payload);
    }

    internal int MicrophoneGeneration { get { lock (_menuGate) return _microphoneGeneration; } }
    internal int ModeGeneration { get { lock (_menuGate) return _modeGeneration; } }

    private void QueueModeMenu(bool advanceGeneration)
    {
        lock (_menuGate)
        {
            if (_disposed || _modeMenu is null) return;
            if (advanceGeneration) _modeGeneration = NextGeneration(_modeGeneration);
            _pendingModeLine = SerializeModeMenu(_modeMenu, _modeGeneration);
            StartWriterLocked();
        }
    }

    private void QueueMicrophoneMenu(bool advanceGeneration)
    {
        lock (_menuGate)
        {
            if (_disposed || _microphoneMenu is null) return;
            if (advanceGeneration) _microphoneGeneration = NextGeneration(_microphoneGeneration);
            _pendingMicrophoneLine = SerializeMicrophoneMenu(_microphoneMenu, _microphoneGeneration);
            StartWriterLocked();
        }
    }

    private static int NextGeneration(int generation) => generation == int.MaxValue ? 1 : generation + 1;

    private void StartWriterLocked()
    {
        if (_menuWriterRunning || _process is null) return;
        _menuWriterRunning = true;
        // ast-grep-ignore: no-discarded-task-run -- a publish runs on the UI thread and must not block on the helper's stdin pipe; DrainMenusAsync catches its own write failures and the next helper start re-sends the snapshots.
        _ = Task.Run(DrainMenusAsync);
    }

    // One writer at a time, always sending the newest snapshot of each list: a burst of
    // changes (a mode list reload adds rows one by one) collapses to the last line. Each
    // list has its own pending line, so neither can overwrite the other's.
    private async Task DrainMenusAsync()
    {
        while (true)
        {
            string? status;
            string? modes;
            string? microphones;
            StreamWriter? input;
            lock (_menuGate)
            {
                (status, _pendingStatusLine) = (_pendingStatusLine, null);
                (modes, _pendingModeLine) = (_pendingModeLine, null);
                (microphones, _pendingMicrophoneLine) = (_pendingMicrophoneLine, null);
                input = _process is { } process ? TryGetInput(process) : null;
                if (status is null && modes is null && microphones is null || input is null)
                {
                    _menuWriterRunning = false;
                    return;
                }
            }
            try
            {
                if (status is not null) await input.WriteAsync(status + "\n").ConfigureAwait(false);
                if (modes is not null) await input.WriteAsync(modes + "\n").ConfigureAwait(false);
                if (microphones is not null) await input.WriteAsync(microphones + "\n").ConfigureAwait(false);
                await input.FlushAsync().ConfigureAwait(false);
            }
            catch { /* The helper went away; the next start re-sends the snapshots. */ }
        }
    }

    private static StreamWriter? TryGetInput(Process process)
    {
        try { return process.StandardInput; }
        catch (InvalidOperationException) { return null; }
    }

    private static string? ResolveScript()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "DesktopCompanions", "status-notifier.py"),
            "/usr/share/hyperwhisper/companions/status-notifier.py"
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private void StopHelper()
    {
        _readerCancellation?.Cancel();
        lock (_menuGate) { _pendingStatusLine = _pendingModeLine = _pendingMicrophoneLine = null; }
        if (_process is { HasExited: false })
            try { _process.Kill(entireProcessTree: true); _process.WaitForExit(2000); } catch { }
        lock (_menuGate)
        {
            _process?.Dispose();
            _process = null;
        }
        _readerCancellation?.Dispose();
        _readerCancellation = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        lock (_menuGate) { _disposed = true; }
        StopHelper();
        ActionRequested = null;
        ShowRequested = null;
        HideRequested = null;
        QuitRequested = null;
        Unavailable = null;
    }
}
