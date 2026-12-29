using System.Diagnostics;
using System.Text;
using System.Text.Unicode;
using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux.Platform.Injection;

internal sealed class CommandClipboardBackend : ILinuxClipboardBackend, IDisposable
{
    private const int MaximumSnapshotBytes = 32 * 1024 * 1024;
    private const int MaximumTranscriptBytes = 8 * 1024 * 1024;
    private const string PrivacyHintMimeType = "x-kde-passwordManagerHint";
    private readonly string? _copy;
    private readonly string? _paste;
    private readonly bool _wayland;
    private readonly INativeClipboardOwner? _nativeOwner;
    // Hyprland drops a clipboard write from an X11 client while no X11 window has the focus, and tells nobody.
    private readonly bool _nativeWritesCanBeDropped;

    public CommandClipboardBackend()
    {
        _wayland = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        _copy = FindExecutable(_wayland ? "wl-copy" : "xclip");
        _paste = FindExecutable(_wayland ? "wl-paste" : "xclip");
        if ((_copy is null || _paste is null) && _wayland)
        {
            _wayland = false;
            _copy = FindExecutable("xclip");
            _paste = _copy;
        }
        if (_wayland)
        {
            // Stable Avalonia is hosted by XWayland. Owning CLIPBOARD through
            // that same X server lets the compositor bridge one multi-target
            // selection to native Wayland clients on GNOME and KDE.
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")))
                _nativeOwner = new NativeX11ClipboardOwner(allowXWayland: true);
            _nativeWritesCanBeDropped = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP")?.Split(':')
                .Contains("Hyprland", StringComparer.OrdinalIgnoreCase) == true;
        }
        else _nativeOwner = new NativeX11ClipboardOwner();
    }

    internal CommandClipboardBackend(string copy, string paste, bool wayland, INativeClipboardOwner? nativeOwner,
        bool nativeWritesCanBeDropped = false)
    {
        _nativeWritesCanBeDropped = nativeWritesCanBeDropped;
        _copy = copy;
        _paste = paste;
        _wayland = wayland;
        _nativeOwner = nativeOwner;
    }

    public LinuxTextInjectionCapabilities GetCapabilities() => new(
        _copy is not null && _paste is not null,
        _copy is null || _paste is null ? "none" : _wayland
            ? _nativeOwner?.IsAvailable == true ? "wayland-wl-clipboard+xwayland-owner" : "wayland-wl-clipboard"
            : "x11-xclip",
        false,
        _nativeOwner?.IsAvailable == true,
        false,
        false,
        _nativeOwner?.IsAvailable == true
            ? ClipboardHistoryPrivacyCapability.BestEffortAvailable
            : ClipboardHistoryPrivacyCapability.Unsupported);

    public async ValueTask<PlatformResult<ClipboardSnapshot?>> CaptureAsync(CancellationToken token)
    {
        if (_paste is null) return PlatformResult<ClipboardSnapshot?>.Failure("clipboard_unavailable", "No supported clipboard helper is installed.");
        var listed = await RunAsync(_paste, ListArguments(), null, token, 64 * 1024).ConfigureAwait(false);
        if (listed.IsFailure) return PlatformResult<ClipboardSnapshot?>.Failure(listed.Error!.Code, listed.Error.Message);
        var formats = ParseFormats(Encoding.UTF8.GetString(listed.Value!));
        if (formats.Count > 64)
            return PlatformResult<ClipboardSnapshot?>.Failure("clipboard_snapshot_invalid", "The clipboard advertises too many formats.");
        var captured = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var total = 0;
        foreach (var format in formats)
        {
            var value = await RunAsync(_paste, ReadArguments(format), null, token,
                MaximumSnapshotBytes - total).ConfigureAwait(false);
            if (value.IsFailure)
            {
                if (value.Error!.Code == "clipboard_snapshot_too_large")
                    return PlatformResult<ClipboardSnapshot?>.Failure(value.Error.Code, value.Error.Message);
                return PlatformResult<ClipboardSnapshot?>.Failure("clipboard_capture_incomplete",
                    "A clipboard MIME payload could not be captured; the clipboard was left unchanged.");
            }
            total = checked(total + value.Value!.Length);
            if (total > MaximumSnapshotBytes)
                return PlatformResult<ClipboardSnapshot?>.Failure("clipboard_snapshot_too_large", "The clipboard exceeds the private snapshot limit.");
            captured[format] = value.Value;
        }
        return PlatformResult<ClipboardSnapshot?>.Success(captured.Count == 0 ? null : new ClipboardSnapshot(captured));
    }

    public async ValueTask<PlatformResult> RestoreAsync(ClipboardSnapshot snapshot, CancellationToken token)
    {
        if (_copy is null) return PlatformResult.Failure("clipboard_unavailable", "No supported clipboard helper is installed.");
        if (snapshot.Formats.Count == 0) return PlatformResult.Success();
        var validation = ValidateSnapshot(snapshot);
        if (validation.IsFailure) return validation;
        if (_nativeOwner?.IsAvailable == true)
            return await OwnAsync(_nativeOwner, _wayland ? WithBridgedTextFormats(snapshot) : snapshot, token)
                .ConfigureAwait(false);
        if (snapshot.Formats.Count > 1)
            return PlatformResult.Failure("clipboard_restore_partial",
                "No multi-format clipboard owner is available; the clipboard was left unchanged.");
        var preferred = SelectPreferred(snapshot.Formats);
        var restored = await WriteAsync(preferred.Key, preferred.Value, token).ConfigureAwait(false);
        if (restored.IsFailure) return PlatformResult.Failure(restored.Error!.Code, restored.Error.Message);
        return PlatformResult.Success();
    }

    public async ValueTask<PlatformResult> SetTextAsync(string text, ClipboardHistoryPrivacyPolicy privacyPolicy,
        CancellationToken token)
    {
        if (_copy is null) return PlatformResult.Failure("clipboard_unavailable", "No supported clipboard helper is installed.");
        var textBytes = Encoding.UTF8.GetBytes(text);
        if (textBytes.Length > MaximumTranscriptBytes)
            return PlatformResult.Failure("clipboard_text_too_large", "The transcript exceeds the private clipboard limit.");
        if (privacyPolicy == ClipboardHistoryPrivacyPolicy.BestEffort && _nativeOwner?.IsAvailable == true)
        {
            var payload = new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                [PrivacyHintMimeType] = "secret"u8.ToArray(),
            };
            foreach (var format in PlainTextFormats) payload[format] = textBytes;
            return await OwnAsync(_nativeOwner, new ClipboardSnapshot(payload), token).ConfigureAwait(false);
        }
        // No explicit target. Both helpers advertise their whole plain-text alias set when they are
        // not pinned to one: xclip answers STRING, UTF8_STRING, TEXT and text/plain as well as
        // text/plain;charset=utf-8, and wl-copy does the same. Pinning the type to
        // text/plain;charset=utf-8 published that one atom alone, and an app that asks for
        // UTF8_STRING -- which is most GTK and Qt apps, and every terminal -- got nothing back, so
        // paste did nothing after a transcription. One helper can only own one target set at a
        // time, so a second run would replace the first rather than add to it.
        var result = await WriteAsync(null, textBytes, token).ConfigureAwait(false);
        return result.IsSuccess ? PlatformResult.Success() : PlatformResult.Failure(result.Error!.Code, result.Error.Message);
    }

    // A write takes a moment to reach the Wayland side, so other content counts only from the first time on.
    // The second bounds the whole check, a hanging helper included: the transcript waits for it.
    private static readonly TimeSpan ReadbackSettle = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan ReadbackLimit = TimeSpan.FromMilliseconds(1500);

    private enum Readback { Arrived, OtherContent, Unknown }

    /// <summary>
    /// Takes the clipboard through the X11 owner. Where such a write can be dropped, it reads the clipboard
    /// back, and writes through wl-copy when the clipboard holds other content: otherwise the paste that
    /// follows inserts what was there before (#3349). wl-copy holds one kind of content, so a restore of text
    /// with HTML then keeps the text only. That is why a check that failed or ran out of time proves nothing
    /// and leaves the owner's write in place.
    /// </summary>
    private async Task<PlatformResult> OwnAsync(INativeClipboardOwner owner, ClipboardSnapshot snapshot, CancellationToken token)
    {
        var owned = await owner.OwnAsync(snapshot, token).ConfigureAwait(false);
        if (owned.IsFailure || !_nativeWritesCanBeDropped) return owned;
        var content = snapshot.Formats.Where(pair => pair.Key != PrivacyHintMimeType && pair.Value.Length > 0)
            .ToDictionary(StringComparer.Ordinal);
        if (content.Count == 0 || !await WasDroppedAsync(content, token).ConfigureAwait(false)) return owned;
        var preferred = SelectPreferred(content);
        var arguments = WriteArguments(PlainTextFormats.Contains(preferred.Key, StringComparer.Ordinal) ? null : preferred.Key);
        // --sensitive is the same history hint; wl-copy has it since 2.3 and refuses it before.
        if (snapshot.Formats.ContainsKey(PrivacyHintMimeType)
            && (await RunAsync(_copy!, ["--sensitive", .. arguments], preferred.Value, token, discardOutput: true).ConfigureAwait(false)).IsSuccess)
            return PlatformResult.Success();
        var written = await RunAsync(_copy!, arguments, preferred.Value, token, discardOutput: true).ConfigureAwait(false);
        return written.IsSuccess ? PlatformResult.Success() : PlatformResult.Failure(written.Error!.Code, written.Error.Message);
    }

    /// <summary>True only when a complete, clean read shows that the clipboard holds something else.</summary>
    private async Task<bool> WasDroppedAsync(IReadOnlyDictionary<string, byte[]> content, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(ReadbackLimit);
        var clock = Stopwatch.StartNew();
        try
        {
            while (true)
            {
                var settled = clock.Elapsed >= ReadbackSettle;
                var readback = await ReadBackAsync(content, limit.Token).ConfigureAwait(false);
                if (readback == Readback.Arrived) return false;
                if (readback == Readback.OtherContent && settled) return true;
                await Task.Delay(40, limit.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }

    private async Task<Readback> ReadBackAsync(IReadOnlyDictionary<string, byte[]> content, CancellationToken token)
    {
        ExternalProcessResult listed;
        try
        {
            listed = await ExternalProcessRunner.RunAsync(_paste!, ListArguments(), null, token,
                maximumOutputBytes: 64 * 1024, captureError: true).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException
            or InvalidDataException or TimeoutException or System.ComponentModel.Win32Exception)
        { return Readback.Unknown; }
        if (listed.ExitCode != 0)
        {
            // wl-paste reports an empty clipboard as an error too ("No selection" before 2.1).
            var error = Encoding.UTF8.GetString(listed.Error ?? []);
            return error.Contains("Nothing is copied", StringComparison.Ordinal) || error.Contains("No selection", StringComparison.Ordinal)
                ? Readback.OtherContent : Readback.Unknown;
        }
        var texts = content.Where(pair => IsPlainText(pair.Key)).Select(pair => pair.Value).ToArray();
        var readback = Readback.OtherContent;
        foreach (var format in ParseFormats(Encoding.UTF8.GetString(listed.Output)))
        {
            // Hyprland offers the X11 text targets under their MIME names, so any plain-text name may be ours.
            var expected = content.TryGetValue(format, out var exact) ? [exact] : IsPlainText(format) ? texts : [];
            if (expected.Length == 0) continue;
            var read = await RunAsync(_paste!, ReadArguments(format), null, token, MaximumSnapshotBytes).ConfigureAwait(false);
            if (read.IsSuccess && expected.Any(bytes => read.Value.AsSpan().SequenceEqual(bytes))) return Readback.Arrived;
            // wl-paste also succeeds, with no bytes, when the owner refused the read. That is no proof
            // while wl-copy would lose a format; plain text alone loses nothing.
            if (read.IsFailure || (read.Value!.Length == 0 && texts.Length < content.Count)) readback = Readback.Unknown;
        }
        return readback;
    }

    private static bool IsPlainText(string format) => PlainTextFormats.Contains(format, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The plain-text targets a Linux app may ask the selection owner for. The native owner can
    /// hold all of them at once, so it publishes the transcript under every one.
    /// </summary>
    private static readonly string[] PlainTextFormats =
        ["text/plain;charset=utf-8", "text/plain", "UTF8_STRING", "STRING", "TEXT"];

    /// <summary>
    /// Adds the plain-text targets a restored text lacks or holds empty (#3341). Hyprland asks the
    /// X11 owner for TEXT when a client reads text/plain, and for UTF8_STRING when it reads
    /// text/plain;charset=utf-8, even when the owner offers those MIME names themselves. It also
    /// lists the two atoms under the MIME names, so a capture never sees them, and restoring only
    /// what was captured left both MIME types offered but empty. wl-paste exits 0 with no bytes for
    /// such a type, exactly as for a really empty one, so an empty plain-text type is filled only
    /// when another one has the text. Everything else keeps its bytes: a snapshot whose plain text
    /// is all empty, or that has none, is the user's content and is returned as it is.
    /// </summary>
    private static ClipboardSnapshot WithBridgedTextFormats(ClipboardSnapshot snapshot)
    {
        byte[]? Find(string name) => snapshot.Formats.FirstOrDefault(pair => pair.Value.Length > 0
            && string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
        var text = PlainTextFormats.Select(Find).FirstOrDefault(value => value is not null && Utf8.IsValid(value));
        if (text is null) return snapshot;
        var formats = snapshot.Formats
            .Where(pair => pair.Value.Length > 0 || !PlainTextFormats.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
            .ToDictionary(StringComparer.Ordinal);
        foreach (var format in PlainTextFormats)
            formats.TryAdd(format, format == "TEXT" ? Find("text/plain") ?? text : text);
        return new ClipboardSnapshot(formats);
    }

    private IReadOnlyList<string> ListArguments() => _wayland
        ? ["--list-types"]
        : ["-selection", "clipboard", "-target", "TARGETS", "-out"];
    /// <summary>
    /// wl-paste appends a newline to a text type unless told not to, so a capture without
    /// --no-newline holds bytes the clipboard never had: a restore writes them back with an
    /// extra newline, and a transcript never matches its own capture (#1514). wl-paste already
    /// sets it for non-text types, so passing it for every format is safe.
    /// </summary>
    private IReadOnlyList<string> ReadArguments(string format) => _wayland
        ? ["--no-newline", "--type", format]
        : ["-selection", "clipboard", "-target", format, "-out"];
    /// <summary>
    /// A null <paramref name="format"/> leaves the helper on its default target set, which is the
    /// whole plain-text alias family. Only a restore of a captured non-text format needs to pin
    /// one exact target.
    /// </summary>
    private IReadOnlyList<string> WriteArguments(string? format) => _wayland
        ? format is null ? [] : ["--type", format]
        : format is null ? ["-selection", "clipboard", "-in"] : ["-selection", "clipboard", "-target", format, "-in"];

    private static IReadOnlyList<string> ParseFormats(string output) => output
        .Split(['\r', '\n', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(value => value is not "TARGETS" and not "TIMESTAMP" and not "MULTIPLE" and not "SAVE_TARGETS")
        .Distinct(StringComparer.Ordinal)
        .Take(65)
        .ToArray();

    private static KeyValuePair<string, byte[]> SelectPreferred(IReadOnlyDictionary<string, byte[]> formats)
    {
        foreach (var name in new[] { "text/plain;charset=utf-8", "UTF8_STRING", "text/plain", "STRING" })
            if (formats.TryGetValue(name, out var value)) return new(name, value);
        return formats.First();
    }

    /// <summary>
    /// wl-copy and xclip -in both fork a child that keeps serving the selection after the helper
    /// exits, and that child inherits the helper's stdout and stderr. Their output is never read, so
    /// a write discards it: the runner then waits for the helper's own exit, not for pipes the child
    /// holds open, which made every write wait out the 5 s timeout and fail (#1528).
    /// </summary>
    private Task<PlatformResult<byte[]>> WriteAsync(string? format, byte[] input, CancellationToken token) =>
        RunAsync(_copy!, WriteArguments(format), input, token, discardOutput: true);

    private static async Task<PlatformResult<byte[]>> RunAsync(string executable, IReadOnlyList<string> arguments,
        byte[]? input, CancellationToken token, int maximumOutputBytes = int.MaxValue, bool discardOutput = false)
    {
        try
        {
            var result = await ExternalProcessRunner.RunAsync(executable, arguments, input, token,
                maximumOutputBytes: maximumOutputBytes, discardOutput: discardOutput).ConfigureAwait(false);
            return result.ExitCode == 0 ? PlatformResult<byte[]>.Success(result.Output)
                : PlatformResult<byte[]>.Failure("clipboard_command_failed", "The clipboard helper reported an error.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (InvalidDataException)
        { return PlatformResult<byte[]>.Failure("clipboard_snapshot_too_large", "The clipboard exceeds the private snapshot limit."); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        { return PlatformResult<byte[]>.Failure("clipboard_command_failed", "The clipboard helper failed."); }
    }

    private static PlatformResult ValidateSnapshot(ClipboardSnapshot snapshot)
    {
        if (snapshot.Formats.Count > 64)
            return PlatformResult.Failure("clipboard_snapshot_invalid", "The clipboard snapshot has too many formats.");
        long total = 0;
        foreach (var pair in snapshot.Formats)
        {
            if (string.IsNullOrWhiteSpace(pair.Key) || pair.Key.IndexOfAny(['\0', '\r', '\n']) >= 0)
                return PlatformResult.Failure("clipboard_snapshot_invalid", "The clipboard snapshot contains an invalid MIME type.");
            total += pair.Value.LongLength;
            if (total > MaximumSnapshotBytes)
                return PlatformResult.Failure("clipboard_snapshot_too_large", "The clipboard exceeds the private snapshot limit.");
        }
        return PlatformResult.Success();
    }

    internal static string? FindExecutable(string name)
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            if (directory.Length == 0) continue;
            var path = Path.Combine(directory, name);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    public void Dispose() => _nativeOwner?.Dispose();
}
