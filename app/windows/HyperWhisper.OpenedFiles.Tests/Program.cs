using System.Diagnostics;
using System.IO.Pipes;
using System.Text.RegularExpressions;
using HyperWhisper.Services;
using HyperWhisper.Services.OpenedFiles;

// Console harness for files opened with Open With or a command line: the arguments,
// the type filter, the queue, the hand-off between two processes, and the types the
// installers register. Prints PASS/FAIL per check and "x/y tests passed"; exits 1 on
// any failure.

// "--send <pipe> <file>" makes this process the second one of a hand-off.
if (args is ["--send", var targetPipe, var file])
    return await OpenedFileHandoff.SendAsync(targetPipe, [file], TimeSpan.FromSeconds(30)) ? 0 : 1;

var failures = 0;
var checks = 0;
var folder = Path.Combine(Path.GetTempPath(), "hw private folder");
var poll = TimeSpan.FromMilliseconds(5);

string InFolder(string name) => Path.Combine(folder, name);

// ---------------------------------------------------------------- types

await Check("the picker's filter string is unchanged and comes from the shared list", () =>
{
    Assert(SupportedAudioFiles.DialogFilter == "Audio Files (*.wav;*.mp3;*.m4a)|*.wav;*.mp3;*.m4a|All Files (*.*)|*.*",
        $"unexpected filter '{SupportedAudioFiles.DialogFilter}'");
    return Task.CompletedTask;
});

await Check("the type filter accepts the picker's types in any case and nothing else", () =>
{
    foreach (var name in new[] { "a.wav", "a.mp3", "a.m4a", "UPPER.WAV", "two.dots.mp3" })
        Assert(SupportedAudioFiles.IsSupported(InFolder(name)), $"{name} was refused");
    foreach (var name in new[] { "notes.txt", "clip.mp4", "no-extension", "mp3", "a.mp3.txt", "a.wav " })
        Assert(!SupportedAudioFiles.IsSupported(InFolder(name)), $"{name} was accepted");
    return Task.CompletedTask;
});

foreach (var installer in new[] { "setup-x64.iss", "setup-arm64.iss" })
{
    await Check($"{installer} registers exactly the app's types, as an alternative only", () =>
    {
        var script = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, installer));
        var entries = script.Split('\n').Select(line => line.Trim()).Where(line => line.StartsWith("Root:")).ToArray();

        const string key = @"Software\Classes\Applications\{#MyAppExeName}";
        string Subkey(string entry) => Regex.Match(entry, "Subkey: \"([^\"]*)\"").Groups[1].Value;

        var types = entries.Where(entry => Subkey(entry) == key + @"\SupportedTypes")
            .Select(entry => Regex.Match(entry, "ValueName: \"([^\"]*)\"").Groups[1].Value);
        Assert(types.Order().SequenceEqual(SupportedAudioFiles.Extensions.Order()),
            $"registered [{string.Join(", ", types)}], the app takes [{string.Join(", ", SupportedAudioFiles.Extensions)}]");

        // Anything under an extension's own key could change its default app.
        Assert(entries.All(entry => entry.StartsWith("Root: HKA;") && (Subkey(entry) == key || Subkey(entry).StartsWith(key + @"\"))),
            "an entry is outside the app's own Applications key, or not in the install's own hive");
        Assert(entries.Any(entry => Subkey(entry) == key && entry.Contains("uninsdeletekey")),
            "uninstall does not remove the key");
        Assert(entries.Any(entry => Subkey(entry) == key + @"\shell\open\command"
                && entry.EndsWith("ValueData: \"\"\"{app}\\{#MyAppExeName}\"\" \"\"%1\"\"\"")),
            "the open command does not pass the quoted file");
        return Task.CompletedTask;
    });
}

// ---------------------------------------------------------------- arguments

await Check("arguments become full paths against the launching folder, in order", () =>
{
    var elsewhere = Path.Combine(Path.GetTempPath(), "other", "x.mp3");
    var resolved = OpenedFileArguments.Resolve(
        ["b c.wav", elsewhere, "", "  ", Path.Combine("..", "up.m4a"), "bad\0name.wav"], folder);
    Assert(resolved.SequenceEqual([InFolder("b c.wav"), elsewhere, Path.Combine(Path.GetTempPath(), "up.m4a")]),
        $"resolved [{string.Join(" | ", resolved)}]");
    Assert(OpenedFileArguments.Resolve([], folder).Count == 0, "no arguments gave a file");
    return Task.CompletedTask;
});

// ---------------------------------------------------------------- queue

await Check("files opened before the app is ready wait, then run in order; others are dropped", async () =>
{
    LoggingService.Lines.Clear();
    var queue = new OpenedFileQueue(poll);
    queue.Open([InFolder("first.wav"), InFolder("readme.txt"), InFolder("second.m4a")]);
    Assert(queue.PendingCount == 2, $"{queue.PendingCount} files queued, expected 2");

    var done = new List<string>();
    queue.Configure(() => true, path => { done.Add(path); return Task.CompletedTask; });
    await queue.DrainTask;

    Assert(done.SequenceEqual([InFolder("first.wav"), InFolder("second.m4a")]), $"ran [{string.Join(" | ", done)}]");
    Assert(LoggingService.Lines.Any(line => line.Contains("readme.txt")), "the dropped file was not logged");
    Assert(!LoggingService.Lines.Any(line => line.Contains("hw private folder")), "a log line holds the full path");
});

await Check("files run one at a time, including one opened during an import", async () =>
{
    var queue = new OpenedFileQueue(poll);
    var events = new List<string>();
    queue.Configure(() => true, async path =>
    {
        var name = Path.GetFileName(path);
        events.Add("start " + name);
        if (name == "a.wav")
            queue.Open([InFolder("c.wav")]);
        await Task.Delay(10);
        events.Add("end " + name);
    });
    queue.Open([InFolder("a.wav"), InFolder("b.wav")]);
    await queue.DrainTask;

    Assert(events.SequenceEqual(["start a.wav", "end a.wav", "start b.wav", "end b.wav", "start c.wav", "end c.wav"]),
        string.Join(", ", events));

    queue.Open([InFolder("d.wav")]);
    await queue.DrainTask;
    Assert(events[^1] == "end d.wav", "a file opened after the queue emptied did not run");
});

await Check("a file opened while the app is busy waits for it and then runs", async () =>
{
    var queue = new OpenedFileQueue(poll);
    var busy = true;
    var ran = 0;
    queue.Configure(() => !Volatile.Read(ref busy), _ => { Interlocked.Increment(ref ran); return Task.CompletedTask; });
    queue.Open([InFolder("a.wav")]);
    await Task.Delay(100);
    Assert(ran == 0 && queue.PendingCount == 1, "the file did not wait");
    Volatile.Write(ref busy, false);
    await queue.DrainTask.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(ran == 1, "the file did not run once the app was free");
});

await Check("an import that throws does not strand the next file", async () =>
{
    var queue = new OpenedFileQueue(poll);
    var ran = 0;
    queue.Configure(() => true, _ => ++ran == 1 ? throw new IOException("gone") : Task.CompletedTask);
    queue.Open([InFolder("a.wav"), InFolder("b.wav")]);
    await queue.DrainTask;
    Assert(ran == 2, $"{ran} imports ran, expected 2");
});

await Check("stopping drops the waiting files and takes no more", async () =>
{
    var queue = new OpenedFileQueue(poll);
    var running = new TaskCompletionSource();
    var ran = 0;
    queue.Configure(() => true, _ => { ran++; return running.Task; });
    queue.Open([InFolder("a.wav"), InFolder("b.wav")]);
    queue.Stop();
    queue.Open([InFolder("c.wav")]);
    running.SetResult();
    await queue.DrainTask;
    Assert(ran == 1 && queue.PendingCount == 0, $"{ran} imports ran after the stop, expected only the running one");
});

// ---------------------------------------------------------------- framing

await Check("a message carries every path exactly, even one with an unpaired surrogate", () =>
{
    string[] paths = [InFolder("a b.wav"), InFolder("日本語 🎙.mp3"), InFolder("broken\uD800name.m4a")];
    var message = OpenedFileHandoff.Encode(paths)!;
    Assert(OpenedFileHandoff.Decode(message.AsSpan(4))!.SequenceEqual(paths), "the paths changed on the way");
    return Task.CompletedTask;
});

await Check("malformed payloads and oversized messages are refused", () =>
{
    Assert(OpenedFileHandoff.Decode([]) == null, "an empty payload was accepted");
    Assert(OpenedFileHandoff.Decode([1, 2, 3]) == null, "half a character was accepted");
    Assert(OpenedFileHandoff.Decode(OpenedFileHandoff.Encode(["relative.wav"]).AsSpan(4)) == null, "a relative path was accepted");
    Assert(OpenedFileHandoff.Decode(OpenedFileHandoff.Encode([InFolder("a.wav"), ""]).AsSpan(4)) == null, "an empty path was accepted");
    Assert(OpenedFileHandoff.Encode([new string('x', OpenedFileHandoff.MaxMessageBytes)]) == null, "an oversized message was built");
    return Task.CompletedTask;
});

// ---------------------------------------------------------------- hand-off

await Check("files sent before the running instance listens still arrive", async () =>
{
    var pipe = NewPipeName();
    var send = OpenedFileHandoff.SendAsync(pipe, [InFolder("early.wav")], TimeSpan.FromSeconds(10));
    await Task.Delay(200);
    await using var listener = new Listener(pipe);
    Assert(await send, "the hand-off failed");
    Assert(listener.Received.SequenceEqual([InFolder("early.wav")]), "the file did not arrive");
});

// Explorer starts one process per selected file. Real processes, because a connect
// blocks a pool thread: fifteen in this one would starve the listener beside them.
await Check("fifteen processes at once all deliver", async () =>
{
    await using var listener = new Listener(NewPipeName());
    var files = Enumerable.Range(0, 15).Select(i => InFolder($"{i}.wav")).ToArray();
    var senders = files.Select(name => Process.Start(Environment.ProcessPath!, ["--send", listener.Pipe, name])).ToArray();
    foreach (var sender in senders)
    {
        using (sender)
        {
            await sender.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            Assert(sender.ExitCode == 0, "a hand-off failed");
        }
    }

    Assert(listener.Received.Order().SequenceEqual(files.Order()), $"{listener.Received.Length} files arrived, expected {files.Length}");
});

await Check("a bad client is refused and the next one is served", async () =>
{
    await using var listener = new Listener(NewPipeName());
    byte[][] bad =
    [
        [],                             // connects and leaves
        [8, 0, 0, 0, 1, 2],             // stops half way
        [0xFF, 0xFF, 0xFF, 0x7F],       // claims 2 GB
        [0xFF, 0xFF, 0xFF, 0xFF],       // claims a negative size
        [3, 0, 0, 0, 1, 2, 3],          // half a character
    ];
    foreach (var bytes in bad)
    {
        await using (var client = await ConnectAsync(listener.Pipe))
        {
            await client.WriteAsync(bytes);
        }

        Assert(await OpenedFileHandoff.SendAsync(listener.Pipe, [InFolder("good.wav")], TimeSpan.FromSeconds(10)),
            $"the listener did not survive [{string.Join(' ', bytes)}]");
    }

    Assert(listener.Received.Length == bad.Length && listener.Received.All(path => path == InFolder("good.wav")),
        "a bad message was delivered");
});

await Check("a client that never speaks cannot hold the pipe", async () =>
{
    await using var listener = new Listener(NewPipeName());
    await using var silent = await ConnectAsync(listener.Pipe);
    Assert(await OpenedFileHandoff.SendAsync(listener.Pipe, [InFolder("a.wav")], TimeSpan.FromSeconds(10)),
        "the silent client kept the pipe");
});

await Check("the second process gives up when nobody answers", async () =>
{
    var watch = Stopwatch.StartNew();
    Assert(!await OpenedFileHandoff.SendAsync(NewPipeName(), [InFolder("a.wav")], TimeSpan.FromMilliseconds(300)),
        "a hand-off to nobody succeeded");

    // Someone holds the pipe and never answers.
    var pipe = NewPipeName();
    await using var mute = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    var connected = mute.WaitForConnectionAsync();
    Assert(!await OpenedFileHandoff.SendAsync(pipe, [InFolder("a.wav")], TimeSpan.FromMilliseconds(300)),
        "a hand-off without an answer succeeded");
    await connected;
    Assert(watch.Elapsed < TimeSpan.FromSeconds(5), $"giving up took {watch.Elapsed}");
});

await Check("an instance that is closing refuses the files", async () =>
{
    await using var listener = new Listener(NewPipeName(), accept: false);
    Assert(!await OpenedFileHandoff.SendAsync(listener.Pipe, [InFolder("a.wav")], TimeSpan.FromSeconds(10)),
        "the second process was told the files were taken");
});

Console.WriteLine($"{checks - failures}/{checks} tests passed");
return failures == 0 ? 0 : 1;

async Task Check(string name, Func<Task> body)
{
    checks++;
    try
    {
        await body();
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception ex)
    {
        failures++;
        Console.WriteLine($"FAIL {name}: {ex.Message}");
    }
}

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static string NewPipeName() => $"hw-test-{Guid.NewGuid():N}";

static async Task<NamedPipeClientStream> ConnectAsync(string pipe)
{
    var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
    await client.ConnectAsync(10_000);
    return client;
}

/// <summary>A running instance: listens until disposed and keeps what it receives.</summary>
internal sealed class Listener : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly List<string> _received = [];
    private readonly Task _listening;

    public Listener(string pipe, bool accept = true)
    {
        Pipe = pipe;
        _listening = OpenedFileHandoff.ListenAsync(pipe, paths =>
        {
            lock (_received) _received.AddRange(paths);
            return accept;
        }, TimeSpan.FromSeconds(1), _stop.Token);
    }

    public string Pipe { get; }

    public string[] Received
    {
        get { lock (_received) return [.. _received]; }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await _listening.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
