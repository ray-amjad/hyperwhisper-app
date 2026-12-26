using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace HyperWhisper.Linux.Platform.Desktop;

/// <summary>What became of files a second launch was started with.</summary>
public enum OpenedFileDelivery
{
    /// <summary>The running instance has them; this process can exit.</summary>
    HandedOver,
    /// <summary>The running instance ended; this process is the instance now.</summary>
    TookOver,
    /// <summary>Nobody has them. The user has to be told.</summary>
    Failed,
}

/// <summary>
/// Opened files on the single-instance socket. A plain second launch sends the one byte 1; this
/// message starts with 2, then a 4-byte little-endian length and the full paths as UTF-8 separated by
/// NUL, which no path can contain. The instance answers <see cref="Kept"/> or <see cref="Closing"/>.
/// A build from before this message reads the 2 as a plain launch and hangs up, so no answer means
/// the files were not taken.
/// </summary>
internal static class OpenedFileHandoff
{
    internal const byte FilesMessage = 2;
    internal const byte Closing = 0, Kept = 1;
    // Far above any command line (ARG_MAX), also when every relative path grew by its folder.
    internal const int MaxPayloadBytes = 8 * 1024 * 1024;
    private const int HeaderBytes = 1 + sizeof(int);
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>The whole message, or null when there are too many paths to send.</summary>
    internal static byte[]? Encode(IReadOnlyList<string> files)
    {
        var text = string.Join('\0', files);
        var length = Encoding.UTF8.GetByteCount(text);
        if (length > MaxPayloadBytes) return null;
        var message = new byte[HeaderBytes + length];
        message[0] = FilesMessage;
        BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(1), length);
        Encoding.UTF8.GetBytes(text, message.AsSpan(HeaderBytes));
        return message;
    }

    /// <summary>The paths that follow the first byte, or null for a message this build must refuse.</summary>
    internal static async Task<IReadOnlyList<string>?> ReadAsync(Socket client, CancellationToken token)
    {
        var header = new byte[sizeof(int)];
        if (!await FillAsync(client, header, token).ConfigureAwait(false)) return null;
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxPayloadBytes) return null;
        var payload = new byte[length];
        if (!await FillAsync(client, payload, token).ConfigureAwait(false)) return null;
        var files = StrictUtf8.GetString(payload).Split('\0');
        // A sender that gave up in the meantime has told its user the files were not taken.
        var senderLeft = client.Poll(0, SelectMode.SelectRead) && client.Available == 0;
        return !senderLeft && Array.TrueForAll(files, Path.IsPathFullyQualified) ? files : null;
    }

    private static async Task<bool> FillAsync(Socket client, Memory<byte> buffer, CancellationToken token)
    {
        while (buffer.Length > 0)
        {
            var read = await client.ReceiveAsync(buffer, SocketFlags.None, token).ConfigureAwait(false);
            if (read == 0) return false;
            buffer = buffer[read..];
        }
        return true;
    }

    internal enum Answer { NobodyListens, Kept, Closing, None }

    /// <summary>Sends one message and waits for the answer. Never throws.</summary>
    internal static Answer Ask(string socketPath, byte[] message, TimeSpan timeout)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try { socket.Connect(new UnixDomainSocketEndPoint(socketPath)); }
        catch { return Answer.NobodyListens; }
        try
        {
            socket.SendTimeout = socket.ReceiveTimeout = (int)timeout.TotalMilliseconds;
            for (var sent = 0; sent < message.Length;) sent += socket.Send(message.AsSpan(sent));
            var answer = new byte[1];
            return socket.Receive(answer) == 0 ? Answer.None : answer[0] switch
            {
                Kept => Answer.Kept,
                Closing => Answer.Closing,
                _ => Answer.None,
            };
        }
        catch { return Answer.None; }
    }
}
