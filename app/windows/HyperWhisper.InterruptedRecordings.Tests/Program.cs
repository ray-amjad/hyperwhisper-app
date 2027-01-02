using System.Diagnostics;
using HyperWhisper.InterruptedRecordings.Tests;
using HyperWhisper.Services;
using NAudio.Wave;

// Console harness for dictations a crash cut off: which files are recovered, the header
// repair, and a second crash at each step of the recovery. The recordings come from a real
// NAudio WaveFileWriter in a process that is really killed. Prints PASS/FAIL per check and
// "x/y tests passed"; exits 1 on any failure.

const int Second = 32_000; // 16 kHz, 16-bit, mono

// "--record <path> <bytes>": record like AudioRecorderService, then wait to be killed.
if (args is ["--record", var recordPath, var recordBytes])
{
    var writer = new WaveFileWriter(recordPath, new WaveFormat(16000, 16, 1));
    foreach (var buffer in Pcm(int.Parse(recordBytes)).Chunk(3200)) writer.Write(buffer, 0, buffer.Length);
    Console.WriteLine("recording");
    Thread.Sleep(Timeout.Infinite);
    GC.KeepAlive(writer);
}

// "--recover-and-die <folder> <history> <recordings> <step>": die at that step of the recovery.
if (args is ["--recover-and-die", var dieFolder, var dieHistory, var dieRecordings, var dieStep])
{
    InterruptedRecordingRecovery.Run(dieFolder, DateTime.UtcNow, new FileHistory(dieHistory, dieRecordings)
    {
        AtStep = step => { if (step == dieStep) Process.GetCurrentProcess().Kill(); },
    });
    return 0;
}

var failures = 0;
var checks = 0;

Check("a killed recording has its audio on disk under a header with sizes of 0", rig =>
{
    var path = rig.Killed(3 * Second);
    var bytes = File.ReadAllBytes(path);
    Assert(BitConverter.ToUInt32(bytes, 4) == 0, "the RIFF size is filled in");
    Assert(BitConverter.ToUInt32(bytes, 42) == 0, "the data size is filled in");
    // NAudio's FileStream holds back less than one 4096-byte buffer.
    Assert(bytes.Length > 3 * Second - 4096, $"only {bytes.Length} bytes reached the disk");
});

Check("a killed recording becomes one row that plays, with its start time and its real duration", rig =>
{
    var path = rig.Killed(3 * Second);
    var started = File.GetCreationTimeUtc(path);
    var audioBytes = (new FileInfo(path).Length - 46) / 2 * 2;
    Assert(rig.Run() == 1, "nothing was recovered");

    var row = rig.History.Rows.Single();
    InterruptedRecordingFiles.IsDictation(path, out var id);
    Assert(row.Id == id, "the row does not have the recording's id");
    Assert(row.StartedUtc == started, $"dated {row.StartedUtc:O}, the recording started {started:O}");
    Assert(Math.Abs(row.DurationSeconds - audioBytes / (double)Second) < 0.0001, $"duration {row.DurationSeconds}");
    Assert(Path.GetDirectoryName(row.AudioPath) == rig.Recordings, "the audio is not in the recordings folder");
    Assert(!File.Exists(path), "the temp file is still there");
    AssertPlays(row.AudioPath, audioBytes);
    Assert(BitConverter.ToUInt32(File.ReadAllBytes(row.AudioPath), 4) == new FileInfo(row.AudioPath).Length - 8, "wrong RIFF size");
});

Check("a second pass changes nothing", rig =>
{
    rig.Killed(Second);
    rig.Run();
    var before = rig.History.Rows.Single();
    Assert(rig.Run() == 0, "the second pass recovered something");
    Assert(rig.History.Rows.Single() == before && File.Exists(before.AudioPath), "the second pass changed the row or its audio");
});

foreach (var step in new[] { "before-row", "after-row", "before-copy", "before-move", "after-move" })
{
    Check($"a second crash {step} loses no audio and adds no second row", rig =>
    {
        var path = rig.Killed(2 * Second);
        var audioBytes = (new FileInfo(path).Length - 46) / 2 * 2;
        rig.RecoverAndDie(step);

        foreach (var row in rig.History.Rows) Assert(File.Exists(row.AudioPath), "after the crash the row names a missing file");
        Assert(rig.History.Rows.Count == (step == "before-row" ? 0 : 1), "the crash did not hit the step");

        rig.Run();
        var recovered = rig.History.Rows.Single();
        Assert(Path.GetDirectoryName(recovered.AudioPath) == rig.Recordings, "the audio was not moved");
        Assert(!File.Exists(path), "the temp file is still there");
        Assert(Directory.GetFiles(rig.Recordings).Length == 1, "an extra copy was left behind");
        AssertPlays(recovered.AudioPath, audioBytes);
    });
}

Check("a crash halfway through the copy is copied again", rig =>
{
    var path = rig.Killed(Second);
    InterruptedRecordingFiles.IsDictation(path, out var id);
    rig.RecoverAndDie("before-copy");
    File.WriteAllBytes(Path.Combine(rig.Recordings, $"{id}.wav"), File.ReadAllBytes(path)[..5000]);
    rig.Run();
    AssertPlays(rig.History.Rows.Single().AudioPath, atLeast: Second - 4096);
});

Check("a live recording of another process is not touched, and is recovered once that process dies", rig =>
{
    var path = rig.NewFile();
    var live = rig.StartRecording(path, Second);
    var before = new FileInfo(path).Length;
    Assert(rig.Run() == 0 && rig.History.Rows.Count == 0, "a live recording got a row");
    Assert(new FileInfo(path).Length == before, "a live recording was changed");
    Kill(live);
    Assert(rig.Run() == 1, "the recording was not recovered after its process died");
});

Check("a recording that started at or after the cutoff is not touched", rig =>
{
    var path = rig.Killed(Second);
    Assert(rig.Run(File.GetCreationTimeUtc(path)) == 0 && File.Exists(path), "a file newer than the cutoff was taken");
});

Check("onboarding recordings are deleted, never recovered, and left alone while live", rig =>
{
    var path = rig.NewFile("hyperwhisper_onboarding_");
    Assert(InterruptedRecordingFiles.IsOnboarding(path), "not recognised as onboarding");
    var live = rig.StartRecording(path, Second);
    rig.Run();
    Assert(File.Exists(path), "a live onboarding recording was deleted");
    Kill(live);
    Assert(rig.Run() == 0 && rig.History.Rows.Count == 0, "an onboarding recording got a row");
    Assert(!File.Exists(path), "a crashed onboarding recording was kept");
});

Check("converted, Local API and other files are not recordings", rig =>
{
    var recording = File.ReadAllBytes(rig.Killed(Second));
    rig.Clear();
    string[] names =
    [
        $"hyperwhisper_converted_{Guid.NewGuid()}.wav", $"hyperwhisper-localapi-{Guid.NewGuid():N}.wav",
        $"hyperwhisper_{Guid.NewGuid()}.wave", "hyperwhisper_notes.wav", $"{Guid.NewGuid()}.wav",
    ];
    foreach (var name in names) File.WriteAllBytes(Path.Combine(rig.Folder, name), recording);
    Assert(rig.Run() == 0 && rig.History.Rows.Count == 0, "a file that is no recording got a row");
    foreach (var name in names)
        Assert(File.ReadAllBytes(Path.Combine(rig.Folder, name)).SequenceEqual(recording), $"{name} was touched");
});

Check("a cancelled or saved recording whose temp file stayed never comes back", rig =>
{
    var path = rig.NewFile();
    using (var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1))) writer.Write(Pcm(Second), 0, Second);
    Assert(rig.Run() == 0 && rig.History.Rows.Count == 0, "a finished recording got a row");
    Assert(File.Exists(path), "a finished recording was deleted");
});

Check("a file a History row already names gets no second row", rig =>
{
    var path = rig.Killed(Second);
    var row = new Row(Guid.NewGuid(), DateTime.UtcNow, 1, path);
    rig.History.Save([row]);
    Assert(rig.Run() == 0 && rig.History.Rows.Single() == row, "the file got a second row");
    Assert(File.Exists(path), "the row's audio was deleted");
});

Check("a recovered recording the user deleted does not come back when its temp file stayed", rig =>
{
    var path = rig.Killed(Second);
    rig.RecoverAndDie("after-move");
    Assert(File.Exists(path), "the temp file is gone");
    rig.History.Save([]);
    Assert(rig.Run() == 0 && rig.History.Rows.Count == 0, "a deleted recording came back");
});

Check("a file with no whole audio frame is deleted, with no row", rig =>
{
    foreach (var length in new[] { 0, 20, 44, 46, 47 })
    {
        var path = rig.Killed(Second);
        File.WriteAllBytes(path, File.ReadAllBytes(path)[..length]);
        Assert(rig.Run() == 0 && rig.History.Rows.Count == 0, $"a file of {length} bytes got a row");
        Assert(!File.Exists(path), $"a file of {length} bytes was kept");
    }
});

Check("half a frame at the end is cut off", rig =>
{
    var path = rig.Killed(Second);
    File.WriteAllBytes(path, File.ReadAllBytes(path)[..(46 + 1001)]);
    rig.Run();
    AssertPlays(rig.History.Rows.Single().AudioPath, 1000);
    Assert(new FileInfo(rig.History.Rows.Single().AudioPath).Length == 1046, "the half frame is still there");
});

Check("a crash between the two header sizes is still recovered", rig =>
{
    var path = rig.Killed(Second);
    var bytes = File.ReadAllBytes(path);
    BitConverter.GetBytes((uint)bytes.Length - 8).CopyTo(bytes, 4);
    File.WriteAllBytes(path, bytes);
    Assert(rig.Run() == 1, "not recovered");
});

Check("a file that is no WAV is kept, with no row", rig =>
{
    var path = rig.NewFile();
    File.WriteAllBytes(path, new byte[5000]);
    Assert(rig.Run() == 0 && rig.History.Rows.Count == 0, "got a row");
    Assert(File.Exists(path), "was deleted");
});

Check("a row that is not safely stored leaves the file as it was, for the next start", rig =>
{
    var path = rig.Killed(Second);
    var before = File.ReadAllBytes(path);
    Assert(rig.Run(history: new FileHistory(rig.HistoryFile, rig.Recordings) { RefusesRows = true }) == 0, "counted as added");
    Assert(File.ReadAllBytes(path).SequenceEqual(before), "the file was changed");
    Assert(rig.Run() == 1, "the next start did not recover it");
});

Check("audio that cannot be moved plays from the temp file, and is moved at a later start", rig =>
{
    var path = rig.Killed(Second);
    // As a full disk does: the copy fails.
    rig.Run(history: new FileHistory(rig.HistoryFile, Path.Combine(rig.Recordings, "missing")));
    Assert(rig.History.Rows.Single().AudioPath == path, "the row does not name the temp file");
    AssertPlays(path, atLeast: Second - 4096);

    rig.Run(history: new FileHistory(rig.HistoryFile, rig.Recordings) { RefusesMoves = true });
    Assert(rig.History.Rows.Single().AudioPath == path && File.Exists(path), "a refused move lost the temp file");
    Assert(Directory.GetFiles(rig.Recordings).Length == 0, "a refused move left its copy behind");

    rig.Run();
    Assert(rig.History.Rows.Single().AudioPath != path && !File.Exists(path), "never moved");
});

// "after-": the History write is committed, and then a subscriber to its event throws.
foreach (var step in new[] { "after-row", "before-move", "after-move" })
{
    Check($"an error {step} never leaves the row without its audio, and the next start finishes it", rig =>
    {
        var path = rig.Killed(Second);
        var audioBytes = (new FileInfo(path).Length - 46) / 2 * 2;
        rig.Run(history: new FileHistory(rig.HistoryFile, rig.Recordings)
        {
            AtStep = reached => { if (reached == step) throw new InvalidOperationException("a subscriber failed"); },
        });
        var row = rig.History.Rows.Single();
        Assert((row.AudioPath == path) == (step != "after-move"), $"the error did not hit the step: the row names {row.AudioPath}");
        Assert(File.Exists(row.AudioPath), "the row names a missing file");
        Assert(rig.Files.SequenceEqual([row.AudioPath]), "a file no row names was left behind");
        if (step != "after-row") AssertPlays(row.AudioPath, audioBytes);

        Assert(rig.Run() == 0, "the next start added a second row");
        var recovered = rig.History.Rows.Single();
        Assert(Path.GetDirectoryName(recovered.AudioPath) == rig.Recordings, "the audio was not moved");
        Assert(!File.Exists(path), "the temp file is still there");
        Assert(Directory.GetFiles(rig.Recordings).Length == 1, "an extra copy was left behind");
        AssertPlays(recovered.AudioPath, audioBytes);
    });
}

Check("a recording the user deletes after a refused move leaves no file and does not come back", rig =>
{
    rig.Killed(Second);
    rig.Run(history: new FileHistory(rig.HistoryFile, rig.Recordings)
    {
        AtStep = step => { if (step == "before-move") throw new IOException("the database refused the update"); },
    });
    // As History deletes a row: the row, then the file it names.
    var row = rig.History.Rows.Single();
    rig.History.Save([]);
    File.Delete(row.AudioPath);
    Assert(rig.Files.Length == 0, "a file of the deleted recording is still there");
    Assert(rig.Run() == 0 && rig.History.Rows.Count == 0, "the deleted recording came back");
});

foreach (var step in new[] { "before-move", "after-move" })
{
    Check($"an error {step} with a History that cannot be read keeps both files, and the next start finishes it", rig =>
    {
        var path = rig.Killed(Second);
        var failed = false;
        rig.Run(history: new FileHistory(rig.HistoryFile, rig.Recordings)
        {
            AtStep = reached =>
            {
                failed |= reached == step;
                if (failed) throw new IOException("the database cannot be read");
            },
        });
        Assert(File.Exists(path) && Directory.GetFiles(rig.Recordings).Length == 1, "a file the row may name was deleted");

        Assert(rig.Run() == 0, "the next start added a second row");
        var row = rig.History.Rows.Single();
        Assert(Path.GetDirectoryName(row.AudioPath) == rig.Recordings, "the audio was not moved");
        Assert(rig.Files.SequenceEqual([row.AudioPath]), "an extra file was left behind");
        AssertPlays(row.AudioPath, atLeast: Second - 4096);
    });
}

// The copy holds the temp file open, so on Windows History cannot delete it then.
foreach (var copyFails in new[] { false, true })
{
    Check($"a row the user deletes during a copy that {(copyFails ? "fails" : "works")} leaves no file and does not come back", rig =>
    {
        rig.Killed(Second);
        var recordings = copyFails ? Path.Combine(rig.Recordings, "missing") : rig.Recordings;
        rig.Run(history: new FileHistory(rig.HistoryFile, recordings)
        {
            AtStep = step => { if (step == "before-copy") rig.History.Save([]); },
        });
        Assert(rig.Files.Length == 0, "a file of the deleted recording is still there");
        Assert(rig.Run() == 0 && rig.History.Rows.Count == 0, "the deleted recording came back");
    });
}

Check("one bad file does not stop the others, and a missing folder is fine", rig =>
{
    rig.Killed(Second);
    rig.Killed(Second);
    var thrown = false;
    var history = new FileHistory(rig.HistoryFile, rig.Recordings)
    {
        AtStep = step => { if (step == "before-row" && !thrown) { thrown = true; throw new IOException("database is locked"); } },
    };
    Assert(rig.Run(history: history) == 1, "the second file was not recovered");
    Assert(rig.Run() == 1 && rig.History.Rows.Count == 2, "the first file was lost");
    Assert(InterruptedRecordingRecovery.Run(Path.Combine(rig.Folder, "missing"), DateTime.UtcNow, rig.History) == 0, "a missing folder recovered something");
});

Check("a recording stopped by a quit is recovered at the next start", rig =>
{
    var path = rig.NewFile();
    using (var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1))) writer.Write(Pcm(Second), 0, Second);
    InterruptedRecordingFiles.MarkInterrupted(path);
    Assert(rig.Run() == 1, "not recovered");
    AssertPlays(rig.History.Rows.Single().AudioPath, Second);
    InterruptedRecordingFiles.MarkInterrupted(path); // the file is gone: must not throw
});

Check("a cancelled recording whose stop failed and whose file cannot be deleted does not come back", rig =>
{
    var path = rig.Killed(Second);
    if (OperatingSystem.IsWindows())
    {
        using var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        InterruptedRecordingFiles.Discard(path);
    }
    else
    {
        File.SetUnixFileMode(rig.Folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        InterruptedRecordingFiles.Discard(path);
        File.SetUnixFileMode(rig.Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
    Assert(File.Exists(path), "the setup did not keep the file");
    Assert(rig.Run() == 0 && rig.History.Rows.Count == 0, "a cancelled recording came back");

    InterruptedRecordingFiles.Discard(path);
    Assert(!File.Exists(path), "a file that can be deleted was kept");
});

Check("a scratch profile records in its own folder; the default keeps %TEMP% and its file name", rig =>
{
    var variable = AppPaths.AppDataRootOverrideEnvironmentVariable;
    var original = Environment.GetEnvironmentVariable(variable);
    try
    {
        Environment.SetEnvironmentVariable(variable, null);
        var real = InterruptedRecordingFiles.NewPath(onboarding: false);
        Assert(Path.TrimEndingDirectorySeparator(Path.GetTempPath()) == Path.GetDirectoryName(real), $"the default records in {real}");
        Assert(Path.GetFileName(real).StartsWith("hyperwhisper_") && InterruptedRecordingFiles.IsDictation(real, out _), "the default name changed");

        Environment.SetEnvironmentVariable(variable, Path.Combine(rig.Folder, "scratch"));
        var scratch = InterruptedRecordingFiles.NewPath(onboarding: false);
        Assert(Path.GetDirectoryName(scratch) == AppPaths.ProfileTempRecordingsDirectory, $"a scratch profile records in {scratch}");
        Assert(Directory.Exists(AppPaths.ProfileTempRecordingsDirectory), "the scratch folder was not made");
        Assert(InterruptedRecordingFiles.Folder != Path.GetTempPath(), "a scratch profile searches the shared folder");
        Assert(InterruptedRecordingFiles.IsOnboarding(InterruptedRecordingFiles.NewPath(onboarding: true)), "onboarding files have no name of their own");
    }
    finally
    {
        Environment.SetEnvironmentVariable(variable, original);
    }
});

Check("the log names no folder", _ =>
{
    Assert(!LoggingService.Lines.IsEmpty, "nothing was logged");
    foreach (var line in LoggingService.Lines)
        Assert(!line.Contains(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase), line);
});

Console.WriteLine($"{checks - failures}/{checks} tests passed");
return failures == 0 ? 0 : 1;

void Check(string name, Action<Rig> body)
{
    checks++;
    using var rig = new Rig();
    try
    {
        body(rig);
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
    if (!condition) throw new InvalidOperationException(message);
}

// NAudio's own reader, as History's player and the transcription use.
static void AssertPlays(string path, long audioBytes = -1, long atLeast = 1)
{
    using var reader = new WaveFileReader(path);
    var audio = new byte[reader.Length];
    reader.ReadExactly(audio);
    Assert(audio.Length >= atLeast && (audioBytes < 0 || audio.Length == audioBytes), $"{audio.Length} bytes play, expected {audioBytes}");
    Assert(audio.SequenceEqual(Pcm(audio.Length)), "the audio changed");
}

static byte[] Pcm(int length) => [.. Enumerable.Range(0, length).Select(i => (byte)(i * 7 % 251))];

static void Kill(Process process)
{
    process.Kill();
    process.WaitForExit();
}

internal sealed class Rig : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"hw-interrupted-{Guid.NewGuid():N}");
    private readonly List<Process> _children = [];

    public Rig()
    {
        Directory.CreateDirectory(Folder);
        Directory.CreateDirectory(Recordings);
    }

    public string Folder => Path.Combine(_root, "temp");
    public string Recordings => Path.Combine(_root, "recordings");
    public string HistoryFile => Path.Combine(_root, "history.json");
    public FileHistory History => new(HistoryFile, Recordings);

    /// <summary>Every audio file, in the temp and the recordings folder.</summary>
    public string[] Files => [.. Directory.GetFiles(Folder), .. Directory.GetFiles(Recordings)];

    public string NewFile(string prefix = "hyperwhisper_") => Path.Combine(Folder, $"{prefix}{Guid.NewGuid()}.wav");

    public int Run(DateTime? cutoff = null, FileHistory? history = null) =>
        InterruptedRecordingRecovery.Run(Folder, cutoff ?? DateTime.UtcNow.AddSeconds(1), history ?? History);

    public void Clear()
    {
        foreach (var file in Directory.GetFiles(Folder)) File.Delete(file);
    }

    public Process StartRecording(string path, int bytes)
    {
        var child = Start("--record", path, bytes.ToString());
        if (child.StandardOutput.ReadLine() != "recording") throw new InvalidOperationException("the recorder did not start");
        return child;
    }

    /// <summary>A recording of this many bytes whose process was killed.</summary>
    public string Killed(int bytes)
    {
        var path = NewFile();
        var child = StartRecording(path, bytes);
        child.Kill();
        child.WaitForExit();
        return path;
    }

    public void RecoverAndDie(string step)
    {
        var child = Start("--recover-and-die", Folder, HistoryFile, Recordings, step);
        child.WaitForExit();
        if (child.ExitCode == 0) throw new InvalidOperationException($"the recovery never reached {step}");
    }

    private Process Start(params string[] arguments)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!, arguments) { RedirectStandardOutput = true };
        var child = Process.Start(start)!;
        _children.Add(child);
        return child;
    }

    public void Dispose()
    {
        foreach (var child in _children)
        {
            if (!child.HasExited) child.Kill();
            child.WaitForExit();
            child.Dispose();
        }
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
