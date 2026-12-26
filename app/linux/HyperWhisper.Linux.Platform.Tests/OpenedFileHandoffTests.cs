using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using HyperWhisper.Linux.Platform.Desktop;

/// <summary>Opened files on the single-instance socket, against real sockets and the real lock (#656).</summary>
static class OpenedFileHandoffTests
{
    private static readonly string[] Files = ["/music/a b.mp3", "/music/ünïcode 音.wav", "/odd/new\nline.ogg"];

    public static async Task FilesReachTheInstance(string directory)
    {
        using var instance = new Instance(directory);
        using var second = Coordinator(directory);
        Assert.Equal(OpenedFileDelivery.HandedOver, second.HandOver(Files));
        Assert.True(instance.Received.Single().SequenceEqual(Files), "the files changed on the way");
        // More than a socket buffer holds.
        var many = Enumerable.Range(0, 20_000).Select(i => $"/music/{i:D6}/{new string('x', 40)}.wav").ToArray();
        Assert.Equal(OpenedFileDelivery.HandedOver, second.HandOver(many));
        Assert.True(instance.Received.Last().SequenceEqual(many), "a long list changed on the way");
        await Task.Delay(100);
        Assert.Equal(0, instance.Activations);
        Assert.Success(second.SignalExistingInstance());
        await Until(() => instance.Activations == 1, "a plain launch no longer raises the window");
        Assert.Equal(2, instance.Received.Count);
    }

    public static async Task OldClientStillActivates(string directory)
    {
        using var instance = new Instance(directory);
        using (var client = Connect(instance.Coordinator.SocketPath)) client.Send([1]);
        await Until(() => instance.Activations == 1, "the one-byte launch did not raise the window");
        Assert.Equal(0, instance.Received.Count);
    }

    // The listener of the released build, which holds the lock and reads one byte.
    public static async Task OldServerTakesNothing(string directory)
    {
        using var holder = Coordinator(directory);
        Assert.True(holder.TryAcquire().Value);
        File.Delete(holder.SocketPath); // Its own listener stays on the unlinked socket.
        await AssertOldServer(directory, holder.SocketPath);
    }

    public static Task PreLockServerTakesNothing(string directory) =>
        AssertOldServer(directory, Path.Combine(directory, "instance.sock"));

    private static async Task AssertOldServer(string directory, string socketPath)
    {
        using var stop = new CancellationTokenSource();
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(socketPath));
        listener.Listen(4);
        var activations = 0;
        var serving = Task.Run(async () =>
        {
            while (true)
            {
                using var client = await listener.AcceptAsync(stop.Token);
                if (await client.ReceiveAsync(new byte[1], SocketFlags.None, stop.Token) > 0) Interlocked.Increment(ref activations);
            }
        });
        using var second = Coordinator(directory);
        Assert.Equal(OpenedFileDelivery.Failed, second.HandOver(Files));
        Assert.Equal(1, Volatile.Read(ref activations));
        Assert.True(!serving.IsCompleted, "the older build's listener did not survive");
        Assert.Success(second.SignalExistingInstance());
        await Until(() => Volatile.Read(ref activations) == 2, "the older build stopped answering plain launches");
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => serving);
    }

    public static async Task MalformedMessagesAreRefused(string directory)
    {
        using var instance = new Instance(directory, TimeSpan.FromMilliseconds(500));
        byte[][] messages =
        [
            [2], [2, 1, 0], Message(0), Message(-1), Message(int.MaxValue), Message(OpenedFileHandoff.MaxPayloadBytes + 1),
            Message(100, "/short.wav"u8), Message(9, "music.wav"u8), Message(14, "/a.wav\0rel.wav"u8), Message(7, "/a.wav\0"u8),
            Message(6, [(byte)'/', 0xFF, 0xFE, (byte)'.', (byte)'w', (byte)'a']),
        ];
        foreach (var message in messages)
        {
            using var client = Connect(instance.Coordinator.SocketPath);
            client.Send(message);
            client.ReceiveTimeout = 5000;
            Assert.Equal(0, client.Receive(new byte[1]));
        }
        Assert.Equal(0, instance.Received.Count);
        Assert.Equal(0, instance.Activations);
        using var second = Coordinator(directory);
        Assert.Equal(OpenedFileDelivery.Failed, second.HandOver([new string('x', OpenedFileHandoff.MaxPayloadBytes + 1)]));
        Assert.Equal(OpenedFileDelivery.HandedOver, second.HandOver(Files));
        await Task.CompletedTask;
    }

    public static async Task SlowSenderHoldsUpNobody(string directory)
    {
        using var instance = new Instance(directory, TimeSpan.FromSeconds(3));
        using var slow = Connect(instance.Coordinator.SocketPath);
        slow.Send(Message(100, "/half"u8));
        using var second = Coordinator(directory);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(OpenedFileDelivery.HandedOver, second.HandOver(Files));
        Assert.Success(second.SignalExistingInstance());
        await Until(() => instance.Activations == 1, "a plain launch waits behind the slow sender");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"the others waited {clock.Elapsed} for the slow sender");
        slow.ReceiveTimeout = 10_000;
        Assert.Equal(0, slow.Receive(new byte[1]));
        Assert.Equal(1, instance.Received.Count);
    }

    // It has already told its user that the files were not taken.
    public static async Task SenderThatGaveUpIsIgnored(string directory)
    {
        using var instance = new Instance(directory);
        using (var client = Connect(instance.Coordinator.SocketPath)) client.Send(OpenedFileHandoff.Encode(Files)![..^1]);
        using (var client = Connect(instance.Coordinator.SocketPath))
        {
            var message = OpenedFileHandoff.Encode(Files)!;
            client.Send(message.AsSpan(0, message.Length - 1));
            await Task.Delay(100);
            client.Send(message.AsSpan(message.Length - 1));
        }
        await Task.Delay(300);
        Assert.Equal(0, instance.Received.Count);
    }

    public static async Task ManySendersAtOnce(string directory)
    {
        using var instance = new Instance(directory);
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(sender => Task.Factory.StartNew(() =>
        {
            using var second = Coordinator(directory);
            return second.HandOver([.. Enumerable.Range(0, 50).Select(i => $"/{sender}/{i}.wav")]);
        }, TaskCreationOptions.LongRunning)));
        Assert.True(results.All(result => result == OpenedFileDelivery.HandedOver), string.Join(",", results));
        Assert.Equal(12, instance.Received.Count);
        foreach (var files in instance.Received)
        {
            var sender = files[0].Split('/')[1];
            Assert.True(files.SequenceEqual(Enumerable.Range(0, 50).Select(i => $"/{sender}/{i}.wav")), "two senders got mixed up");
        }
    }

    public static async Task TakesOverFromAQuittingInstance(string directory)
    {
        using var instance = new Instance(directory);
        instance.Takes = false;
        using var second = Coordinator(directory);
        var delivery = Task.Run(() => second.HandOver(Files));
        await Until(() => instance.Asked == 1, "the quitting instance was not asked");
        await Task.Delay(400);
        Assert.True(!delivery.IsCompleted, "the launch did not wait for the instance to quit");
        Assert.Equal(1, instance.Asked);
        instance.Coordinator.Release();
        Assert.Equal(OpenedFileDelivery.TookOver, await delivery.WaitAsync(TimeSpan.FromSeconds(10)));
        using var third = Coordinator(directory);
        Assert.True(!third.TryAcquire().Value, "the launch that took over does not hold the profile");
    }

    public static async Task TakesOverFromACrashedInstance(string directory)
    {
        using var instance = new Instance(directory);
        // Dies after it read the files and before it answered.
        var died = Task.CompletedTask;
        instance.OnAsked = () => { died = Task.Run(instance.Coordinator.Release); Thread.Sleep(200); throw new InvalidOperationException(); };
        using var second = Coordinator(directory);
        Assert.Equal(OpenedFileDelivery.TookOver, await Task.Run(() => second.HandOver(Files)).WaitAsync(TimeSpan.FromSeconds(10)));
        await died;
    }

    private static LinuxSingleInstanceCoordinator Coordinator(string directory, TimeSpan? clientTimeout = null) =>
        new(new FakeAppPaths(directory)) { ClientTimeout = clientTimeout ?? TimeSpan.FromSeconds(5) };

    private static byte[] Message(int length, ReadOnlySpan<byte> payload = default)
    {
        var message = new byte[5 + payload.Length];
        message[0] = 2;
        BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(1), length);
        payload.CopyTo(message.AsSpan(5));
        return message;
    }

    private static Socket Connect(string path)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Connect(new UnixDomainSocketEndPoint(path));
        return socket;
    }

    private static async Task Until(Func<bool> condition, string message)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition(), message);
    }

    /// <summary>The running app: owns the profile and keeps what it is given.</summary>
    private sealed class Instance : IDisposable
    {
        private int _activations, _asked;
        public Instance(string directory, TimeSpan? clientTimeout = null)
        {
            Coordinator = OpenedFileHandoffTests.Coordinator(directory, clientTimeout);
            Coordinator.ActivationRequested += (_, _) => Interlocked.Increment(ref _activations);
            Coordinator.FilesReceived = files =>
            {
                Interlocked.Increment(ref _asked);
                OnAsked?.Invoke();
                if (Takes) Received.Enqueue(files);
                return Takes;
            };
            Assert.True(Coordinator.TryAcquire() is { IsSuccess: true, Value: true });
        }
        public LinuxSingleInstanceCoordinator Coordinator { get; }
        public ConcurrentQueue<IReadOnlyList<string>> Received { get; } = new();
        public bool Takes { get; set; } = true;
        public Action? OnAsked { get; set; }
        public int Activations => Volatile.Read(ref _activations);
        public int Asked => Volatile.Read(ref _asked);
        public void Dispose() => Coordinator.Dispose();
    }
}
