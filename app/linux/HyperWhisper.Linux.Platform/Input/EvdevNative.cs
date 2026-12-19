using System.Buffers.Binary;

namespace HyperWhisper.Linux.Platform.Input;

internal readonly record struct EvdevEvent(ushort Type, ushort Code, int Value)
{
    public const ushort KeyType = 1;
    public bool IsKey => Type == KeyType && Value is >= 0 and <= 2;
}

internal static class EvdevParser
{
    public const int X64FrameSize = 24;

    public static bool TryParse(ReadOnlySpan<byte> frame, out EvdevEvent input)
    {
        if (frame.Length != X64FrameSize)
        {
            input = default;
            return false;
        }

        input = new EvdevEvent(
            BinaryPrimitives.ReadUInt16LittleEndian(frame[16..18]),
            BinaryPrimitives.ReadUInt16LittleEndian(frame[18..20]),
            BinaryPrimitives.ReadInt32LittleEndian(frame[20..24]));
        return true;
    }
}

internal interface IEvdevSource : IAsyncDisposable
{
    string Id { get; }
    ValueTask<bool> ReadFrameAsync(Memory<byte> frame, CancellationToken cancellationToken);
}

internal interface IEvdevSourceFactory
{
    PlatformOpenResult OpenKeyboardSources();
}

internal sealed record PlatformOpenResult(
    IReadOnlyList<IEvdevSource> Sources,
    string? ErrorCode = null,
    string? ErrorMessage = null);

internal sealed class FileEvdevSource(string path) : IEvdevSource
{
    private readonly FileStream _stream = new(
        path,
        FileMode.Open,
        FileAccess.Read,
        FileShare.ReadWrite,
        EvdevParser.X64FrameSize,
        useAsync: true);

    public string Id { get; } = Path.GetFileName(path);

    public async ValueTask<bool> ReadFrameAsync(Memory<byte> frame, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < frame.Length)
        {
            var read = await _stream.ReadAsync(frame[offset..], cancellationToken);
            if (read == 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }

    public ValueTask DisposeAsync()
    {
        // FileStream.DisposeAsync can wait for an outstanding character-device
        // read. Closing the descriptor synchronously lets desktop shutdown
        // continue while the reader observes cancellation or end-of-stream.
        _stream.Dispose();
        return ValueTask.CompletedTask;
    }
}

internal sealed class LinuxKeyboardSourceFactory : IEvdevSourceFactory
{
    private readonly Func<string[]> _paths;
    private readonly Func<string, IEvdevSource> _open;
    private readonly IInputGroupSource _groups;

    public LinuxKeyboardSourceFactory() : this(KeyboardPaths, path => new FileEvdevSource(path), new SystemInputGroupSource()) { }

    internal LinuxKeyboardSourceFactory(Func<string[]> paths, Func<string, IEvdevSource> open, IInputGroupSource groups)
    {
        _paths = paths;
        _open = open;
        _groups = groups;
    }

    public PlatformOpenResult OpenKeyboardSources()
    {
        try
        {
            var paths = _paths();
            var sources = new List<IEvdevSource>();
            var denied = 0;
            foreach (var path in paths.Order(StringComparer.Ordinal))
            {
                try
                {
                    sources.Add(_open(path));
                }
                catch (UnauthorizedAccessException)
                {
                    denied++;
                }
                catch (IOException)
                {
                }
            }

            if (sources.Count > 0) return new PlatformOpenResult(sources);
            // Only an all-EACCES result is a permission fault. The udev rule makes keyboard nodes
            // root:hyperwhisper-input 0640, so this is the state of a user who has not joined the
            // group, or joined and has not logged in again. Only the code leaves this module.
            if (paths.Length > 0 && denied == paths.Length)
            {
                // A process that already carries the group and is still refused cannot fix this by
                // joining or logging in again: the udev rule has not been applied to the nodes.
                return InputGroupCheck.Check(_groups) switch
                {
                    InputGroupMembership.NeedsRelogin => new PlatformOpenResult([], EvdevErrorCodes.PermissionRelogin,
                        "Keyboard event devices are not readable until you log out and back in."),
                    InputGroupMembership.Active => new PlatformOpenResult([], EvdevErrorCodes.PermissionRules,
                        "Keyboard event devices are not readable although the process has hyperwhisper-input; the udev rule is not applied."),
                    _ => new PlatformOpenResult([], EvdevErrorCodes.PermissionDenied,
                        "Keyboard event devices are not readable without hyperwhisper-input group membership."),
                };
            }
            return new PlatformOpenResult([], "evdev_unavailable", "No readable keyboard event devices were found.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new PlatformOpenResult([], "evdev_enumeration_failed", "Keyboard event devices could not be enumerated.");
        }
    }

    private static string[] KeyboardPaths()
    {
        var paths = Directory.Exists("/dev/input/by-id")
            ? Directory.GetFiles("/dev/input/by-id", "*-event-kbd")
            : [];
        if (paths.Length == 0 && Directory.Exists("/dev/input"))
        {
            paths = Directory.GetFiles("/dev/input", "event*");
        }
        return paths;
    }
}
