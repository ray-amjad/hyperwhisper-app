using System.IO.Compression;
using System.Text;
using HyperWhisper.Diagnostics;

var tests = new (string Name, Func<Task> Run)[]
{
    ("logger emits only fixed fields", LoggerUsesFixedFields),
    ("logger rotates within exact bound", LoggerRotates),
    ("single-file rotation keeps one file", SingleFileRotation),
    ("logger creates owner-only files", LoggerPermissions),
    ("cancelled log write is stable", CancelledLogWrite),
    ("disposed logger failure is stable", DisposedLogger),
    ("concurrent writes remain valid", ConcurrentWrites),
    ("archive has exact allowlisted entries", ExactArchiveEntries),
    ("archive excludes hostile privacy markers", PrivacyMarkersAbsent),
    ("archive discards malformed and oversized log lines", MalformedLogsDiscarded),
    ("archive creates owner-only file", ArchivePermissions),
    ("cancelled export is stable and atomic", CancelledExport),
    ("the text log keeps what support needs and drops what names the user", TextLogRedacts),
    ("the text log rotates, is owner-only and never throws", TextLogRotates),
    ("the archive carries the text log, oldest line first, redacted again", ArchiveCarriesTextLog),
    ("invalid destination is stable", InvalidDestination),
    ("unwritable destination is stable", UnwritableDestination),
};

foreach (var test in tests)
{
    await test.Run();
    Console.WriteLine($"PASS {test.Name}");
}

static async Task LoggerUsesFixedFields()
{
    using var temp = new TempDirectory();
    using var logger = new PrivacySafeRotatingLogger(temp.Path);
    var result = await logger.WriteAsync(new(DateTimeOffset.UnixEpoch, DiagnosticSeverity.Error, DiagnosticComponent.Audio, DiagnosticOutcome.Failed));
    Assert.True(result.Success);
    var text = await File.ReadAllTextAsync(System.IO.Path.Combine(temp.Path, "diagnostics.log"));
    Assert.Contains("Audio", text);
    Assert.DoesNotContain("message", text);
    Assert.True(Encoding.UTF8.GetByteCount(text) <= 256 * 1024);
}

static async Task LoggerRotates()
{
    using var temp = new TempDirectory();
    using var logger = new PrivacySafeRotatingLogger(temp.Path, maxFileBytes: 256, maxFiles: 3);
    for (var index = 0; index < 30; index++)
        Assert.True((await logger.WriteAsync(new(DateTimeOffset.UnixEpoch.AddSeconds(index), DiagnosticSeverity.Information,
            DiagnosticComponent.Application, DiagnosticOutcome.Succeeded))).Success);
    var files = Directory.GetFiles(temp.Path).Select(System.IO.Path.GetFileName).Order().ToArray();
    Assert.SequenceEqual(new[] { "diagnostics.log", "diagnostics.log.1", "diagnostics.log.2" }, files);
    Assert.True(files.All(name => new FileInfo(System.IO.Path.Combine(temp.Path, name!)).Length <= 256));
}

static async Task SingleFileRotation()
{
    using var temp = new TempDirectory();
    using var logger = new PrivacySafeRotatingLogger(temp.Path, maxFileBytes: 256, maxFiles: 1);
    for (var index = 0; index < 10; index++)
        await logger.WriteAsync(new(DateTimeOffset.UnixEpoch.AddSeconds(index), DiagnosticSeverity.Information,
            DiagnosticComponent.Application, DiagnosticOutcome.Succeeded));
    Assert.SequenceEqual(new[] { "diagnostics.log" }, Directory.GetFiles(temp.Path).Select(System.IO.Path.GetFileName));
    Assert.True(new FileInfo(System.IO.Path.Combine(temp.Path, "diagnostics.log")).Length <= 256);
}

static async Task LoggerPermissions()
{
    if (!OperatingSystem.IsLinux()) return;
    using var temp = new TempDirectory();
    using var logger = new PrivacySafeRotatingLogger(System.IO.Path.Combine(temp.Path, "logs"));
    await logger.WriteAsync(new(DateTimeOffset.UnixEpoch, DiagnosticSeverity.Warning, DiagnosticComponent.Portal, DiagnosticOutcome.Degraded));
    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
        File.GetUnixFileMode(System.IO.Path.Combine(temp.Path, "logs", "diagnostics.log")));
    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
        File.GetUnixFileMode(System.IO.Path.Combine(temp.Path, "logs")));
}

static async Task CancelledLogWrite()
{
    using var temp = new TempDirectory();
    using var logger = new PrivacySafeRotatingLogger(temp.Path);
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    var result = await logger.WriteAsync(new(DateTimeOffset.UtcNow, DiagnosticSeverity.Information,
        DiagnosticComponent.Application, DiagnosticOutcome.Started), cancellation.Token);
    Assert.Equal(DiagnosticFailure.Cancelled, result.Failure);
}

static async Task DisposedLogger()
{
    using var temp = new TempDirectory();
    var logger = new PrivacySafeRotatingLogger(temp.Path);
    logger.Dispose();
    var result = await logger.WriteAsync(new(DateTimeOffset.UtcNow, DiagnosticSeverity.Information,
        DiagnosticComponent.Application, DiagnosticOutcome.Started));
    Assert.Equal(DiagnosticFailure.LogUnavailable, result.Failure);
}

static async Task ConcurrentWrites()
{
    using var temp = new TempDirectory();
    using var logger = new PrivacySafeRotatingLogger(temp.Path, maxFileBytes: 64 * 1024, maxFiles: 2);
    var writes = Enumerable.Range(0, 32).Select(index => logger.WriteAsync(new(
        DateTimeOffset.UnixEpoch.AddSeconds(index), DiagnosticSeverity.Information,
        DiagnosticComponent.Transcription, DiagnosticOutcome.Succeeded)));
    var results = await Task.WhenAll(writes);
    Assert.True(results.All(result => result.Success));
    var lines = await File.ReadAllLinesAsync(System.IO.Path.Combine(temp.Path, "diagnostics.log"));
    Assert.Equal(32, lines.Length);
    Assert.True(lines.All(line => line.StartsWith('{') && line.EndsWith('}')));
}

static async Task ExactArchiveEntries()
{
    using var fixture = await Fixture.Create();
    var entries = fixture.Archive.Entries.Select(entry => entry.FullName).Order().ToArray();
    Assert.SequenceEqual(new[] { "capabilities.json", "logs/events.jsonl", "logs/hyperwhisper.log", "system.json" }, entries);
}

static async Task PrivacyMarkersAbsent()
{
    using var temp = new TempDirectory();
    var markers = new[] { "SECRET-KEY-987", "private spoken transcript", "clipboard payload", "support-user@example.invalid", "/home/private-user/voice.wav" };
    var hostile = string.Join('|', markers);
    var injectedValidEvent = "{\"timestampUtc\":\"1970-01-01T00:00:00+00:00\",\"severity\":\"Error\",\"component\":\"Audio\",\"outcome\":\"Failed\",\"message\":\"" + hostile + "\"}";
    await File.WriteAllTextAsync(System.IO.Path.Combine(temp.Path, "diagnostics.log"), hostile + "\n" + injectedValidEvent + "\n");
    var exporter = new DiagnosticArchiveExporter(temp.Path);
    var target = System.IO.Path.Combine(temp.Path, "support.zip");
    var result = await exporter.ExportAsync(target,
        DiagnosticSystemInfo.Create(hostile, hostile, hostile, hostile, hostile, hostile, hostile),
        new(true, true, true, true, true, true, true));
    Assert.True(result.Success);
    var bytes = await File.ReadAllBytesAsync(target);
    var raw = Encoding.Latin1.GetString(bytes);
    foreach (var marker in markers) Assert.DoesNotContain(marker, raw);
    using var archive = ZipFile.OpenRead(target);
    foreach (var entry in archive.Entries)
    {
        using var reader = new StreamReader(entry.Open());
        var content = await reader.ReadToEndAsync();
        foreach (var marker in markers) Assert.DoesNotContain(marker, content);
    }
}

static async Task MalformedLogsDiscarded()
{
    using var temp = new TempDirectory();
    await File.WriteAllTextAsync(System.IO.Path.Combine(temp.Path, "diagnostics.log"),
        "not json SECRET\n" + new string('x', 600) + "\n");
    var target = System.IO.Path.Combine(temp.Path, "support.zip");
    Assert.True((await new DiagnosticArchiveExporter(temp.Path).ExportAsync(target, TestData.SafeSystem(), new(false, false, false, false, false, false, false))).Success);
    using var archive = ZipFile.OpenRead(target);
    using var reader = new StreamReader(archive.GetEntry("logs/events.jsonl")!.Open());
    Assert.Equal(string.Empty, await reader.ReadToEndAsync());
}

static Task TextLogRedacts()
{
    (string Raw, string Logged)[] lines =
    [
        ("OpenAI answered 429: rate limit reached for gpt-4o-mini-transcribe", "OpenAI answered 429: rate limit reached for gpt-4o-mini-transcribe"),
        ("gemma-4-E4B-it-Q4_K_M needs 6 GB", "gemma-4-E4B-it-Q4_K_M needs 6 GB"),
        ("key AIzaSyB-1a_2b-3c_4d-5e was refused", "key [removed] was refused"),
        ("mode 6f9619ff-8b86-d011-b42d-00cf4fc964ff", "mode [removed]"),
        ("API key is missing", "API key is missing"),
        ("models.checksum: The download does not match.", "models.checksum: The download does not match."),
        ("mail support-user@example.invalid now", "mail [email] now"),
        ("could not open /home/private-user/My Notes/voice of Bob.wav today", "could not open [path] today"),
        ("in Foo() in /src/app/File.cs:line 12", "in Foo() in [path]:line 12"),
        ("at file:///home/me/a b.wav, end", "at [path], end"),
        ("no folder ~/Private stuff", "no folder [path] stuff"),
        ("GET https://me:pw@api.example.com/v1/x?key=abc failed", "GET https://api.example.com failed"),
        ("Authorization: Bearer abc123", "Authorization: Bearer [removed]"),
        ("api_key=hunter2, next", "api_key=[removed], next"),
        // Made up, and put together here so that no scanner takes it for a real key.
        ("Incorrect API key provided: sk-proj-" + string.Concat(Enumerable.Repeat("a1B2", 6)) + ".", "Incorrect API key provided: [removed]."),
        ("\"Merger\" is already in your vocabulary.", "[name] is already in your vocabulary."),
        ("the mode 'Therapy notes' can't run", "the mode [name] can't run"),
        ("The file “Meeting Bob.mp3” is empty", "The file [name] is empty"),
        ("interview-bob.mp3 has no sound", "[file] has no sound"),
        ("one\r\n  two", "one | two"),
    ];
    foreach (var (raw, logged) in lines)
    {
        Assert.Equal(logged, DiagnosticText.Redact(raw));
        Assert.Equal(logged, DiagnosticText.Redact(logged));
    }
    Assert.True(DiagnosticText.Redact(new string('a', 100_000) + " /" + new string('b', 100_000)).Length <= 2100);
    foreach (var piece in new[] { "a", "a-", "a1-", "/a", "a.", "\"", "a@", "/ ", "12345678901234-" })
        Assert.True(DiagnosticText.Redact(string.Concat(Enumerable.Repeat(piece, 3000))) != "[a line that could not be checked]");
    Assert.Equal(string.Empty, DiagnosticText.Redact(null));
    return Task.CompletedTask;
}

static async Task TextLogRotates()
{
    using var temp = new TempDirectory();
    var directory = System.IO.Path.Combine(temp.Path, "log");
    var log = new DiagnosticTextLog(directory, 4096);
    for (var index = 0; index < 200; index++) log.Write(DiagnosticSeverity.Error, "Transcription", $"failure number {index}");
    Assert.SequenceEqual(new[] { "hyperwhisper.log", "hyperwhisper.log.1" },
        Directory.GetFiles(directory).Select(System.IO.Path.GetFileName).Order().ToArray());
    Assert.True(Directory.GetFiles(directory).All(path => new FileInfo(path).Length <= 4096));
    var last = (await File.ReadAllLinesAsync(System.IO.Path.Combine(directory, "hyperwhisper.log")))[^1];
    Assert.True(last.EndsWith("Z Error Transcription: failure number 199", StringComparison.Ordinal));
    if (OperatingSystem.IsLinux())
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
            File.GetUnixFileMode(System.IO.Path.Combine(directory, "hyperwhisper.log")));
    // A file where the folder should be.
    var blocked = System.IO.Path.Combine(temp.Path, "blocked");
    await File.WriteAllTextAsync(blocked, "x");
    new DiagnosticTextLog(blocked).Write("Application", "Unhandled", new InvalidOperationException("boom"));
}

static async Task ArchiveCarriesTextLog()
{
    using var temp = new TempDirectory();
    await File.WriteAllTextAsync(System.IO.Path.Combine(temp.Path, "hyperwhisper.log.1"), "older line\n");
    await File.WriteAllTextAsync(System.IO.Path.Combine(temp.Path, "hyperwhisper.log"), "newer line from /home/private-user/x.wav\n");
    var target = System.IO.Path.Combine(temp.Path, "support.zip");
    Assert.True((await new DiagnosticArchiveExporter(temp.Path).ExportAsync(target, TestData.SafeSystem(), new(false, false, false, false, false, false, false))).Success);
    using var archive = ZipFile.OpenRead(target);
    using var reader = new StreamReader(archive.GetEntry("logs/hyperwhisper.log")!.Open());
    Assert.Equal("older line\nnewer line from [path]\n", await reader.ReadToEndAsync());
}

static async Task ArchivePermissions()
{
    if (!OperatingSystem.IsLinux()) return;
    using var fixture = await Fixture.Create();
    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(fixture.Target));
}

static async Task CancelledExport()
{
    using var temp = new TempDirectory();
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    var target = System.IO.Path.Combine(temp.Path, "cancelled.zip");
    var result = await new DiagnosticArchiveExporter(temp.Path).ExportAsync(target, TestData.SafeSystem(),
        new(false, false, false, false, false, false, false), cancellation.Token);
    Assert.Equal(DiagnosticFailure.Cancelled, result.Failure);
    Assert.False(File.Exists(target));
    Assert.False(Directory.GetFiles(temp.Path, "*.tmp").Any());
}

static async Task InvalidDestination()
{
    using var temp = new TempDirectory();
    var result = await new DiagnosticArchiveExporter(temp.Path).ExportAsync(System.IO.Path.Combine(temp.Path, "not-zip.txt"),
        TestData.SafeSystem(), new(false, false, false, false, false, false, false));
    Assert.Equal(DiagnosticFailure.InvalidDestination, result.Failure);
}

static async Task UnwritableDestination()
{
    using var temp = new TempDirectory();
    var blockingFile = System.IO.Path.Combine(temp.Path, "file");
    await File.WriteAllTextAsync(blockingFile, "x");
    var result = await new DiagnosticArchiveExporter(temp.Path).ExportAsync(System.IO.Path.Combine(blockingFile, "support.zip"),
        TestData.SafeSystem(), new(false, false, false, false, false, false, false));
    Assert.Equal(DiagnosticFailure.DestinationUnavailable, result.Failure);
}

sealed class Fixture : IDisposable
{
    private readonly TempDirectory _temp;
    public string Target { get; }
    public ZipArchive Archive { get; }
    private Fixture(TempDirectory temp, string target, ZipArchive archive) => (_temp, Target, Archive) = (temp, target, archive);
    public static async Task<Fixture> Create()
    {
        var temp = new TempDirectory();
        using (var logger = new PrivacySafeRotatingLogger(temp.Path))
            await logger.WriteAsync(new(DateTimeOffset.UnixEpoch, DiagnosticSeverity.Information, DiagnosticComponent.Application, DiagnosticOutcome.Started));
        var target = System.IO.Path.Combine(temp.Path, "support.zip");
        var result = await new DiagnosticArchiveExporter(temp.Path).ExportAsync(target, TestData.SafeSystem(), new(true, false, true, false, true, false, false));
        Assert.True(result.Success);
        return new Fixture(temp, target, ZipFile.OpenRead(target));
    }
    public void Dispose() { Archive.Dispose(); _temp.Dispose(); }
}

static class TestData
{
    public static DiagnosticSystemInfo SafeSystem() => DiagnosticSystemInfo.Create(
        "1.2.3", "Linux", "Debian 12", "Linux 6.1", "X64", "GNOME", "wayland");
}

sealed class TempDirectory : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hyperwhisper-diagnostics-tests", Guid.NewGuid().ToString("N"));
    public TempDirectory() => Directory.CreateDirectory(Path);
    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
    }
}

static class Assert
{
    public static void True(bool value) { if (!value) throw new InvalidOperationException("Expected true."); }
    public static void False(bool value) => True(!value);
    public static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new InvalidOperationException($"Expected {expected}; got {actual}.");
    }
    public static void Contains(string expected, string actual) { if (!actual.Contains(expected, StringComparison.Ordinal)) throw new InvalidOperationException($"Missing {expected}."); }
    public static void DoesNotContain(string expected, string actual) { if (actual.Contains(expected, StringComparison.Ordinal)) throw new InvalidOperationException($"Unexpected {expected}."); }
    public static void SequenceEqual<T>(IEnumerable<T> expected, IEnumerable<T> actual)
    {
        if (!expected.SequenceEqual(actual)) throw new InvalidOperationException("Sequences differ.");
    }
}
