using System.Diagnostics;
using System.IO.Pipes;
using System.Text.RegularExpressions;
using HyperWhisper.Services;
using HyperWhisper.Services.FileJobs;
using HyperWhisper.Services.OpenedFiles;

// Console harness for files opened with Open With or a command line: the arguments,
// the type filter, the queue, the hand-off between two processes, and the types the
// installers register. Then the gate that lets one file job run at a time and asks
// before a second one replaces it. Prints PASS/FAIL per check and "x/y tests passed"; exits 1 on
// any failure.

// "--send <pipe> <file>" makes this process the second one of a hand-off.
if (args is ["--send", var targetPipe, var file])
    return Deliver(targetPipe, [file], TimeSpan.FromSeconds(30)) == OpenedFileDelivery.HandedOver ? 0 : 1;

var failures = 0;
var checks = 0;
var folder = Path.Combine(Path.GetTempPath(), "hw private folder");
var poll = TimeSpan.FromMilliseconds(5);
var limit = TimeSpan.FromSeconds(10);

string InFolder(string name) => Path.Combine(folder, name);

// ---------------------------------------------------------------- types

await Check("the picker's filter string names audio and video and comes from the shared list", () =>
{
    const string patterns = "*.wav;*.mp3;*.m4a;*.flac;*.aiff;*.aif;*.ogg;*.opus;*.mp4;*.mov;*.m4v";
    Assert(SupportedAudioFiles.DialogFilter == $"Audio and Video Files ({patterns})|{patterns}|All Files (*.*)|*.*",
        $"unexpected filter '{SupportedAudioFiles.DialogFilter}'");
    return Task.CompletedTask;
});

await Check("the type filter accepts the picker's types in any case and nothing else", () =>
{
    foreach (var name in new[] { "a.wav", "a.mp3", "a.m4a", "UPPER.WAV", "two.dots.mp3", "a.flac", "a.aiff", "a.aif", "a.ogg", "a.opus", "a.mp4", "a.MOV", "a.m4v" })
        Assert(SupportedAudioFiles.IsSupported(InFolder(name)), $"{name} was refused");
    foreach (var name in new[] { "notes.txt", "a.webm", "no-extension", "mp3", "a.mp3.txt", "a.wav " })
        Assert(!SupportedAudioFiles.IsSupported(InFolder(name)), $"{name} was accepted");
    return Task.CompletedTask;
});

await Check("a cloud mode uploads wav, mp3 and m4a as they are, and only the video types are video", () =>
{
    string[] Where(Func<string, bool> rule) =>
        [.. SupportedAudioFiles.Extensions.Append(".webm").Where(extension => rule(InFolder("A" + extension.ToUpperInvariant())))];
    Assert(Where(SupportedAudioFiles.IsConvertedForUpload).SequenceEqual([".flac", ".aiff", ".aif", ".ogg", ".opus", ".mp4", ".mov", ".m4v"]),
        $"converted: [{string.Join(", ", Where(SupportedAudioFiles.IsConvertedForUpload))}]");
    Assert(Where(SupportedAudioFiles.IsVideo).SequenceEqual([".mp4", ".mov", ".m4v"]),
        $"video: [{string.Join(", ", Where(SupportedAudioFiles.IsVideo))}]");
    return Task.CompletedTask;
});

foreach (var installer in new[] { "setup-x64.iss", "setup-arm64.iss" })
{
    await Check($"{installer} registers exactly the app's types, as an alternative only", () =>
    {
        var script = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, installer));
        var entries = script.Split('\n').Select(line => line.Trim()).Where(line => line.StartsWith("Root:")).ToArray();

        const string classes = @"Software\Classes\";
        const string key = classes + @"Applications\{#MyAppExeName}";
        const string progId = classes + "{#MyAppProgId}";
        string Quoted(string entry, string name) => Regex.Match(entry, name + ": \"([^\"]*)\"").Groups[1].Value;
        string Subkey(string entry) => Quoted(entry, "Subkey");

        void AssertAppTypes(string list, IEnumerable<string> types) =>
            Assert(types.Order().SequenceEqual(SupportedAudioFiles.Extensions.Order()),
                $"{list} has [{string.Join(", ", types)}], the app takes [{string.Join(", ", SupportedAudioFiles.Extensions)}]");

        AssertAppTypes("SupportedTypes", entries.Where(entry => Subkey(entry) == key + @"\SupportedTypes")
            .Select(entry => Quoted(entry, "ValueName")));

        // What Explorer's "Open with" submenu lists.
        AssertAppTypes("OpenWithProgids", entries
            .Select(entry => Regex.Match(Subkey(entry), @"^Software\\Classes\\(\.[^\\]+)\\OpenWithProgids$"))
            .Where(match => match.Success).Select(match => match.Groups[1].Value));

        // An extension's key is shared, and its default value is the default app: only
        // our own named value may go there, and uninstall may only take that back.
        bool IsOwn(string entry) => new[] { key, progId }.Any(own => Subkey(entry) == own || Subkey(entry).StartsWith(own + @"\"));
        Assert(entries.All(entry => entry.StartsWith("Root: HKA;")), "an entry is not in the install's own hive");
        Assert(entries.Where(entry => !IsOwn(entry)).All(entry =>
                SupportedAudioFiles.Extensions.Any(extension => Subkey(entry) == classes + extension + @"\OpenWithProgids")
                && entry.EndsWith("; ValueType: string; ValueName: \"{#MyAppProgId}\"; ValueData: \"\"; Flags: uninsdeletevalue uninsdeletekeyifempty")),
            "an entry outside the app's own keys is not just its removable OpenWithProgids value");
        Assert(Regex.IsMatch(script, "^#define MyAppProgId \"HyperWhisper\\.AudioFile\"\\r?$", RegexOptions.Multiline),
            "the ProgID is not the app's own name");

        foreach (var own in new[] { key, progId })
        {
            Assert(entries.Any(entry => Subkey(entry) == own && entry.EndsWith("Flags: uninsdeletekey")),
                $"uninstall does not remove {own}");
            Assert(entries.Any(entry => Subkey(entry) == own + @"\shell\open\command"
                    && entry.EndsWith("ValueData: \"\"\"{app}\\{#MyAppExeName}\"\" \"\"%1\"\"\"")),
                $"the open command of {own} does not pass the quoted file");
        }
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
    queue.Add([InFolder("first.wav"), InFolder("readme.txt"), InFolder("second.m4a")]);
    queue.Start();
    Assert(queue.PendingCount == 2, $"{queue.PendingCount} files queued, expected 2");

    var done = new List<string>();
    queue.Configure(() => true, path => { done.Add(path); return Task.CompletedTask; });
    await queue.DrainTask;

    Assert(done.SequenceEqual([InFolder("first.wav"), InFolder("second.m4a")]), $"ran [{string.Join(" | ", done)}]");
    Assert(LoggingService.Lines.Any(line => line.Contains("ignored unsupported file")), "the dropped file was not logged");
    Assert(!LoggingService.Lines.Any(line => line.Contains("readme")), "a log line holds the file name");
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
            queue.Add([InFolder("c.wav")]);
            queue.Start();
        await Task.Delay(10);
        events.Add("end " + name);
    });
    queue.Add([InFolder("a.wav"), InFolder("b.wav")]);
    queue.Start();
    await queue.DrainTask;

    Assert(events.SequenceEqual(["start a.wav", "end a.wav", "start b.wav", "end b.wav", "start c.wav", "end c.wav"]),
        string.Join(", ", events));

    queue.Add([InFolder("d.wav")]);
    queue.Start();
    await queue.DrainTask;
    Assert(events[^1] == "end d.wav", "a file opened after the queue emptied did not run");
});

await Check("a file opened while the app is busy waits for it and then runs", async () =>
{
    var queue = new OpenedFileQueue(poll);
    var busy = true;
    var ran = 0;
    queue.Configure(() => !Volatile.Read(ref busy), _ => { Interlocked.Increment(ref ran); return Task.CompletedTask; });
    queue.Add([InFolder("a.wav")]);
    queue.Start();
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
    queue.Add([InFolder("a.wav"), InFolder("b.wav")]);
    queue.Start();
    await queue.DrainTask;
    Assert(ran == 2, $"{ran} imports ran, expected 2");
});

await Check("stopping drops the waiting files and takes no more", async () =>
{
    var queue = new OpenedFileQueue(poll);
    var running = new TaskCompletionSource();
    var ran = 0;
    queue.Configure(() => true, _ => { ran++; return running.Task; });
    queue.Add([InFolder("a.wav"), InFolder("b.wav")]);
    queue.Start();
    queue.Stop();
    queue.Add([InFolder("c.wav")]);
    queue.Start();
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
    var send = Task.Run(() => Deliver(pipe, [InFolder("early.wav")], TimeSpan.FromSeconds(10)));
    await Task.Delay(1200);
    await using var listener = new Listener(pipe);
    Assert(await send == OpenedFileDelivery.HandedOver, "the hand-off failed");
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

        Assert(Deliver(listener.Pipe, [InFolder("good.wav")], TimeSpan.FromSeconds(10)) == OpenedFileDelivery.HandedOver,
            $"the listener did not survive [{string.Join(' ', bytes)}]");
    }

    Assert(listener.Received.Length == bad.Length && listener.Received.All(path => path == InFolder("good.wav")),
        "a bad message was delivered");
});

await Check("a client that never speaks cannot hold the pipe", async () =>
{
    await using var listener = new Listener(NewPipeName());
    await using var silent = await ConnectAsync(listener.Pipe);
    Assert(Deliver(listener.Pipe, [InFolder("a.wav")], TimeSpan.FromSeconds(10)) == OpenedFileDelivery.HandedOver,
        "the silent client kept the pipe");
});

await Check("the second process gives up when nobody answers", async () =>
{
    var watch = Stopwatch.StartNew();
    Assert(Deliver(NewPipeName(), [InFolder("a.wav")], TimeSpan.FromMilliseconds(300)) == OpenedFileDelivery.Failed,
        "a hand-off to nobody succeeded");

    // Someone holds the pipe and never answers.
    var pipe = NewPipeName();
    await using var mute = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    var connected = mute.WaitForConnectionAsync();
    Assert(Deliver(pipe, [InFolder("a.wav")], TimeSpan.FromMilliseconds(300)) == OpenedFileDelivery.Failed,
        "a hand-off without an answer succeeded");
    await connected;
    Assert(watch.Elapsed < TimeSpan.FromSeconds(5), $"giving up took {watch.Elapsed}");
});

// A quit between the hand-off and the UI thread's turn: the files the second process was
// told about are still reported, and later ones are refused.
await Check("every file is either refused or accounted for when the app quits", async () =>
{
    var queue = new OpenedFileQueue(poll);
    await using var listener = new Listener(NewPipeName(), queue.Add);
    Assert(Deliver(listener.Pipe, [InFolder("a.wav")], TimeSpan.FromSeconds(10)) == OpenedFileDelivery.HandedOver,
        "the hand-off waited for the UI thread");
    queue.Stop();
    queue.Stop();
    Assert(queue.Dropped.SequenceEqual([InFolder("a.wav")]), "an accepted file vanished in the quit");

    Assert(Deliver(listener.Pipe, [InFolder("b.wav")], TimeSpan.FromMilliseconds(600)) == OpenedFileDelivery.Failed,
        "a closing instance said it took a file");
    Assert(queue.Dropped.Count == 1, "a refused file was kept as well");
});

await Check("files taken just before the listener stops are still confirmed", async () =>
{
    using var stop = new CancellationTokenSource();
    var pipe = NewPipeName();
    var listening = OpenedFileHandoff.ListenAsync(pipe, _ => { stop.Cancel(); return true; }, TimeSpan.FromSeconds(5), stop.Token);
    Assert(Deliver(pipe, [InFolder("a.wav")], TimeSpan.FromSeconds(3)) == OpenedFileDelivery.HandedOver,
        "the second process was not told the files were taken");
    await listening.WaitAsync(TimeSpan.FromSeconds(5));
});

await Check("the second process takes over once the closing instance is gone", async () =>
{
    await using var listener = new Listener(NewPipeName(), _ => false);
    var tries = 0;
    var thread = Environment.CurrentManagedThreadId;
    var sameThread = true;
    var delivery = OpenedFileHandoff.Deliver(listener.Pipe, [InFolder("a.wav")], TimeSpan.FromSeconds(10), () => false, _ =>
    {
        sameThread &= Environment.CurrentManagedThreadId == thread;
        return ++tries == 3;
    });
    Assert(delivery == OpenedFileDelivery.TookOver && tries == 3, $"{delivery} after {tries} tries");
    Assert(sameThread, "the mutex was tried on another thread");
});

await Check("of several waiting processes one takes over and the others hand their files to it", async () =>
{
    var pipe = NewPipeName();
    var free = 1;
    var next = new List<Listener>();
    var deliveries = await Task.WhenAll(Enumerable.Range(0, 3).Select(i => Task.Factory.StartNew(() =>
    {
        var delivery = OpenedFileHandoff.Deliver(pipe, [InFolder($"{i}.wav")], TimeSpan.FromSeconds(20), () => false, wait =>
        {
            Thread.Sleep(wait);
            return Interlocked.Exchange(ref free, 0) == 1;
        });
        if (delivery == OpenedFileDelivery.TookOver)
            lock (next) next.Add(new Listener(pipe));
        return delivery;
    }, TaskCreationOptions.LongRunning)));

    await using var instance = next.Single();
    Assert(deliveries.Count(delivery => delivery == OpenedFileDelivery.HandedOver) == 2, string.Join(", ", deliveries));
    Assert(instance.Received.Length == 2, $"{instance.Received.Length} files arrived, expected 2");
});

await Check("nobody takes over from an instance that closes for an update", () =>
{
    var tries = 0;
    var updating = false;
    OpenedFileDelivery Send() => OpenedFileHandoff.Deliver(NewPipeName(), [InFolder("a.wav")], TimeSpan.FromSeconds(10),
        () => updating, _ => { tries++; return updating = true; });

    Assert(Send() == OpenedFileDelivery.Failed && tries == 1, "an update that began while waiting was missed");
    Assert(Send() == OpenedFileDelivery.Failed && tries == 1, "the mutex was taken during an update");
    return Task.CompletedTask;
});

// ---------------------------------------------------------------- one file job at a time

await Check("file jobs: a free gate is claimed without a question, and freed by the job's end", async () =>
{
    var gate = new FileJobGate { ConfirmReplace = () => throw new InvalidOperationException("asked with nothing running") };
    var first = await gate.BeginAsync().WaitAsync(limit);
    Assert(first != null && gate.Running == first && gate.IsBusy && !first.IsReplaced, "the first job did not get the gate");
    Assert(gate.TryBegin() == null, "a file that waits its turn got the gate beside a running job");
    gate.End(first!);
    Assert(gate.Running == null && !gate.IsBusy, "the gate stayed held after the job ended");
    var waiting = gate.TryBegin();
    Assert(waiting != null && gate.Running == waiting, "a waiting file did not get the free gate");
    gate.End(waiting!);
});

await Check("file jobs: Keep Running changes nothing", async () =>
{
    var asked = 0;
    var gate = new FileJobGate { ConfirmReplace = () => { asked++; return Task.FromResult(false); } };
    var first = (await gate.BeginAsync())!;
    Assert(await gate.BeginAsync() == null, "the second job started although the first was kept");
    Assert(asked == 1 && gate.Running == first && !first.IsReplaced && !first.Token.IsCancellationRequested,
        "keeping the running job touched it");
    gate.End(first);

    var unwired = new FileJobGate();
    first = (await unwired.BeginAsync())!;
    Assert(await unwired.BeginAsync() == null && !first.IsReplaced, "with nobody to ask, the running job was cancelled");
});

await Check("file jobs: a replacement starts only after the job it cancelled has unwound", async () =>
{
    var gate = new FileJobGate { ConfirmReplace = () => Task.FromResult(true) };
    var first = (await gate.BeginAsync())!;
    var second = gate.BeginAsync();
    Assert(first.IsReplaced && first.Token.IsCancellationRequested, "the running job was not cancelled");
    Assert(gate.Running != null && gate.Running != first && gate.IsBusy, "the gate is not held between the two jobs");
    Assert(gate.TryBegin() == null, "a waiting file slipped in between the two jobs");
    await Task.Delay(50);
    Assert(!second.IsCompleted, "the replacement started while the replaced job was still unwinding");

    gate.End(first);
    var ticket = await second.WaitAsync(limit);
    Assert(ticket != null && gate.Running == ticket && !ticket.IsReplaced, "the replacement did not start");
    gate.End(first);
    Assert(gate.Running == ticket, "a second end of the replaced job freed its replacement's gate");
    gate.End(ticket!);
    Assert(!gate.IsBusy, "the gate stayed held");
});

await Check("file jobs: a job replaced while it waits never starts, and the last one waits for all", async () =>
{
    var gate = new FileJobGate { ConfirmReplace = () => Task.FromResult(true) };
    var first = (await gate.BeginAsync())!;
    var second = gate.BeginAsync();
    var third = gate.BeginAsync();
    await Task.Delay(50);
    Assert(!second.IsCompleted && !third.IsCompleted, "a job started while the first was still unwinding");
    gate.End(first);
    Assert(await second.WaitAsync(limit) == null, "the replaced waiting job started");
    var ticket = await third.WaitAsync(limit);
    Assert(ticket != null && gate.Running == ticket, "the last job did not get the gate");
});

await Check("file jobs: Yes cancels what runs at the answer, not what ran at the question", async () =>
{
    var answer = new TaskCompletionSource<bool>();
    var gate = new FileJobGate { ConfirmReplace = () => answer.Task };
    var first = (await gate.BeginAsync())!;
    var second = gate.BeginAsync();
    Assert(gate.IsAsking && !first.IsReplaced, "the running job was cancelled before the answer");
    gate.End(first);
    Assert(gate.Running == null && gate.IsBusy && gate.TryBegin() == null, "a waiting file started under the question");
    answer.SetResult(true);
    var ticket = await second.WaitAsync(limit);
    Assert(ticket != null && !first.IsReplaced && !gate.IsAsking, "the new job did not start over the ended one");
});

await Check("file jobs: questions come one at a time", async () =>
{
    var answers = new Queue<TaskCompletionSource<bool>>();
    var gate = new FileJobGate();
    gate.ConfirmReplace = () => { var answer = new TaskCompletionSource<bool>(); answers.Enqueue(answer); return answer.Task; };
    var first = (await gate.BeginAsync())!;
    var second = gate.BeginAsync();
    var third = gate.BeginAsync();
    Assert(answers.Count == 1, $"{answers.Count} questions on screen");
    answers.Dequeue().SetResult(false);
    Assert(await second.WaitAsync(limit) == null, "the kept job was replaced");
    Assert(SpinWait.SpinUntil(() => answers.Count == 1, limit), "the second request was dropped");
    answers.Dequeue().SetResult(true);
    Assert(SpinWait.SpinUntil(() => first.IsReplaced, limit), "the second answer cancelled nothing");
    gate.End(first);
    Assert(await third.WaitAsync(limit) != null, "the third job did not start");
});

await Check("file jobs: a question that fails leaves the running job and the gate usable", async () =>
{
    var gate = new FileJobGate { ConfirmReplace = () => throw new IOException("no window") };
    var first = (await gate.BeginAsync())!;
    var threw = false;
    try { await gate.BeginAsync(); }
    catch (IOException) { threw = true; }
    Assert(threw && !gate.IsAsking && gate.Running == first && !first.IsReplaced, "a failed question changed the gate");
});

await Check("file jobs: a cancel callback that throws does not strand the replacement", async () =>
{
    var gate = new FileJobGate { ConfirmReplace = () => Task.FromResult(true) };
    var first = (await gate.BeginAsync())!;
    using var bad = first.Token.Register(() => throw new InvalidOperationException("callback"));
    var second = gate.BeginAsync();
    gate.End(first);
    Assert(await second.WaitAsync(limit) != null, "the replacement did not start");
});

await Check("file jobs: a cancel that comes before the job listens still reaches it", async () =>
{
    var gate = new FileJobGate { ConfirmReplace = () => Task.FromResult(true) };
    var first = (await gate.BeginAsync())!;
    _ = gate.BeginAsync();
    var ran = false;
    using var late = first.Token.Register(() => ran = true);
    Assert(ran, "a callback registered after the cancel did not run");
});

await Check("file jobs: once the app closes, no waiting or new job starts", async () =>
{
    var gate = new FileJobGate { ConfirmReplace = () => Task.FromResult(true) };
    var first = (await gate.BeginAsync())!;
    var waiting = gate.BeginAsync();
    gate.Stop();
    gate.End(first);
    Assert(await waiting.WaitAsync(limit) == null, "ending the running job started the next one during the shutdown");
    Assert(gate.TryBegin() == null && await gate.BeginAsync() == null, "a job started after the stop");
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

// The running instance neither closes nor updates.
static OpenedFileDelivery Deliver(string pipe, string[] files, TimeSpan timeout) =>
    OpenedFileHandoff.Deliver(pipe, files, timeout, isUpdating: () => false, tryTakeOver: wait => { Thread.Sleep(wait); return false; });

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

    public Listener(string pipe, Func<IReadOnlyList<string>, bool>? receive = null)
    {
        Pipe = pipe;
        _listening = OpenedFileHandoff.ListenAsync(pipe, paths =>
        {
            lock (_received) _received.AddRange(paths);
            return receive?.Invoke(paths) ?? true;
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
