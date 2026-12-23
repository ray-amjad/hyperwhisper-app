using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace HyperWhisper.Services.OpenedFiles;

/// <summary>What became of files a second process was started with.</summary>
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
/// Passes opened files from a second process to the running instance, over a named
/// pipe only the current user can use.
///
/// One message per connection: a 4-byte little-endian byte count, then the full paths
/// as UTF-16LE separated by NUL, which no path can contain. The receiver answers with
/// one byte once it has taken the files.
/// </summary>
public static class OpenedFileHandoff
{
    /// <summary>
    /// A Windows command line holds at most 32,767 characters, so a real message stays
    /// well below this even when every relative path grew by its folder.
    /// </summary>
    internal const int MaxMessageBytes = 8 * 1024 * 1024;

    internal const byte Accepted = 1;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(500);

    internal enum SendResult
    {
        Accepted,

        /// <summary>No instance listens, or it is closing. Worth another try.</summary>
        NoAnswer,

        /// <summary>Another try would end the same way.</summary>
        Impossible,
    }

    // =========================================================================
    // FRAMING
    // =========================================================================

    /// <summary>The header and payload for <paramref name="paths"/>, or null when too large.</summary>
    internal static byte[]? Encode(IReadOnlyList<string> paths)
    {
        // The raw UTF-16 units, not an Encoding: NTFS allows names with unpaired
        // surrogates, which an Encoding would replace.
        var payload = MemoryMarshal.AsBytes(string.Join('\0', paths).AsSpan());
        if (payload.Length > MaxMessageBytes)
            return null;

        var message = new byte[sizeof(int) + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(message, payload.Length);
        payload.CopyTo(message.AsSpan(sizeof(int)));
        return message;
    }

    /// <summary>The paths in <paramref name="payload"/>, or null when it is malformed.</summary>
    internal static IReadOnlyList<string>? Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length == 0 || payload.Length % sizeof(char) != 0)
            return null;

        var paths = new string(MemoryMarshal.Cast<byte, char>(payload)).Split('\0');
        return Array.TrueForAll(paths, Path.IsPathFullyQualified) ? paths : null;
    }

    // =========================================================================
    // SECOND PROCESS
    // =========================================================================

    /// <summary>
    /// Hands <paramref name="paths"/> to the running instance or, when that instance is
    /// closing, takes its place. Blocks for at most about <paramref name="timeout"/>;
    /// the running instance may still be starting, or may need that long to close.
    /// </summary>
    /// <param name="isUpdating">
    /// Whether the running instance is closing for an update. Its place is not taken
    /// then: the installer ends every HyperWhisper process.
    /// </param>
    /// <param name="tryTakeOver">
    /// Waits up to the given time to become the instance. Called on this thread, because
    /// the thread that acquires a mutex has to be the one that releases it.
    /// </param>
    public static OpenedFileDelivery Deliver(
        string pipeName,
        IReadOnlyList<string> paths,
        TimeSpan timeout,
        Func<bool> isUpdating,
        Func<TimeSpan, bool> tryTakeOver)
    {
        var clock = Stopwatch.StartNew();
        while (!isUpdating())
        {
            var remaining = timeout - clock.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                LoggingService.Warn($"OpenedFiles: the running instance neither took {paths.Count} file(s) nor closed");
                return OpenedFileDelivery.Failed;
            }

            // On the thread pool, so blocking this thread cannot deadlock the send.
            switch (Task.Run(() => SendAsync(pipeName, paths, remaining)).GetAwaiter().GetResult())
            {
                case SendResult.Accepted:
                    return OpenedFileDelivery.HandedOver;
                case SendResult.Impossible:
                    return OpenedFileDelivery.Failed;
            }

            if (tryTakeOver(TimeSpan.FromMilliseconds(250)))
            {
                if (isUpdating())
                    break;

                return OpenedFileDelivery.TookOver;
            }
        }

        LoggingService.Warn($"OpenedFiles: the running instance is closing for an update; {paths.Count} file(s) not handed over");
        return OpenedFileDelivery.Failed;
    }

    /// <summary>
    /// One attempt to hand <paramref name="paths"/> over. Never throws. Waits briefly for
    /// the pipe, then up to <paramref name="timeout"/> for the answer.
    /// </summary>
    internal static async Task<SendResult> SendAsync(string pipeName, IReadOnlyList<string> paths, TimeSpan timeout)
    {
        try
        {
            if (Encode(paths) is not { } message)
            {
                LoggingService.Warn($"OpenedFiles: {paths.Count} file(s) are too many to hand to the running instance");
                return SendResult.Impossible;
            }

            using var cancellation = new CancellationTokenSource(timeout);
            await using var pipe = new NamedPipeClientStream(
                ".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(ConnectTimeout, cancellation.Token).ConfigureAwait(false);
            await pipe.WriteAsync(message, cancellation.Token).ConfigureAwait(false);

            var answer = new byte[1];
            await pipe.ReadExactlyAsync(answer, cancellation.Token).ConfigureAwait(false);
            if (answer[0] == Accepted)
                return SendResult.Accepted;
        }
        catch (TimeoutException)
        {
            // Nobody listens, or other clients are being served. The caller tries again.
        }
        catch (UnauthorizedAccessException ex)
        {
            // One of the two processes runs as administrator and the other does not.
            LoggingService.Warn($"OpenedFiles: Windows refused the hand-off to the running instance ({ex.Message})");
            return SendResult.Impossible;
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"OpenedFiles: could not hand {paths.Count} file(s) to the running instance ({ex.GetType().Name}: {ex.Message})");
        }

        return SendResult.NoAnswer;
    }

    // =========================================================================
    // RUNNING INSTANCE
    // =========================================================================

    /// <summary>
    /// Listens until <paramref name="cancellationToken"/> is cancelled. Clients are
    /// served one after another; the rest wait in their own connect.
    /// </summary>
    /// <param name="receive">
    /// Takes the paths, on a thread-pool thread, and returns whether it did. True is a
    /// promise: the second process exits on it, so the paths must already be kept.
    /// </param>
    /// <param name="clientTimeout">How long one client may hold the pipe.</param>
    public static async Task ListenAsync(
        string pipeName,
        Func<IReadOnlyList<string>, bool> receive,
        TimeSpan clientTimeout,
        CancellationToken cancellationToken)
    {
        var retryDelay = TimeSpan.FromMilliseconds(250);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(
                    pipeName, PipeDirection.InOut, maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                // One pipe for every client, so its name never disappears between two.
                while (true)
                {
                    await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                    retryDelay = TimeSpan.FromMilliseconds(250);
                    await ServeAsync(pipe, receive, clientTimeout, cancellationToken).ConfigureAwait(false);
                    pipe.Disconnect();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // An instance that is still exiting can hold the name, or a client left
                // while it connected.
                LoggingService.Warn($"OpenedFiles: the hand-off pipe failed, retrying ({ex.GetType().Name}: {ex.Message})");
            }

            try
            {
                await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            retryDelay = TimeSpan.FromSeconds(Math.Min(retryDelay.TotalSeconds * 2, 30));
        }
    }

    private static async Task ServeAsync(
        NamedPipeServerStream pipe,
        Func<IReadOnlyList<string>, bool> receive,
        TimeSpan clientTimeout,
        CancellationToken cancellationToken)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellation.CancelAfter(clientTimeout);
        try
        {
            var header = new byte[sizeof(int)];
            await pipe.ReadExactlyAsync(header, cancellation.Token).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length is <= 0 or > MaxMessageBytes)
            {
                LoggingService.Warn($"OpenedFiles: refused a hand-off of {length} bytes");
                return;
            }

            var payload = new byte[length];
            await pipe.ReadExactlyAsync(payload, cancellation.Token).ConfigureAwait(false);
            if (Decode(payload) is not { } paths)
            {
                LoggingService.Warn("OpenedFiles: refused a malformed hand-off");
                return;
            }

            if (!receive(paths))
                return;

            // Not cancelled with the listener: once the files are taken, the client must
            // hear so even when the app starts to close right now, or it would open them
            // a second time.
            using var answering = new CancellationTokenSource(clientTimeout);
            await pipe.WriteAsync(new[] { Accepted }, answering.Token).ConfigureAwait(false);

            // Disconnecting discards an answer the client has not read yet, so wait for
            // it to hang up.
            await pipe.ReadAsync(header, answering.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LoggingService.Warn($"OpenedFiles: a hand-off failed ({ex.GetType().Name}: {ex.Message})");
        }
    }
}
