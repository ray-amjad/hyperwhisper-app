using System.Text;
using HyperWhisper.Services;

// Console harness for QuickCaptureFileWriter. Prints PASS/FAIL per check and
// "x/y tests passed"; exits 1 on any failure.

var failures = 0;
var checks = 0;
var at = new DateTime(2026, 12, 7, 9, 4, 5, DateTimeKind.Local);

Check("file name matches the Linux spec", () =>
{
    var name = QuickCaptureFileWriter.FileNameFor(at);
    Assert(name == "HyperWhisper 2026-12-07 09-04-05.txt", $"got '{name}'");
});

Check("file name ignores the current culture", () =>
{
    var saved = Thread.CurrentThread.CurrentCulture;
    try
    {
        Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("ar-SA");
        var name = QuickCaptureFileWriter.FileNameFor(at);
        Assert(name == "HyperWhisper 2026-12-07 09-04-05.txt", $"got '{name}'");
    }
    finally { Thread.CurrentThread.CurrentCulture = saved; }
});

Check("default folder is Documents/HyperWhisper/Quick Capture", () =>
{
    var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    var expected = Path.Combine(docs, "HyperWhisper", "Quick Capture");
    Assert(QuickCaptureFileWriter.DefaultFolder() == expected, QuickCaptureFileWriter.DefaultFolder());
    Assert(QuickCaptureFileWriter.ResolveFolder(null) == expected, "null did not resolve to the default");
    Assert(QuickCaptureFileWriter.ResolveFolder("   ") == expected, "blank did not resolve to the default");
    Assert(QuickCaptureFileWriter.ResolveFolder(" /tmp/x ") == "/tmp/x", "a stored folder was not trimmed");
});

Check("writes the transcript only, UTF-8 without BOM, creating the folder", () =>
{
    var dir = Path.Combine(TempRoot(), "nested", "Quick Capture");
    var text = "Héllo wörld — 日本語 ✓\nsecond line";
    var result = QuickCaptureFileWriter.Write(dir, text, at);
    Assert(result.IsSuccess, result.Error ?? "failed");
    Assert(Path.GetFileName(result.Value!) == "HyperWhisper 2026-12-07 09-04-05.txt", result.Value!);
    var bytes = File.ReadAllBytes(result.Value!);
    Assert(!(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF), "file starts with a BOM");
    Assert(Encoding.UTF8.GetString(bytes) == text, "content differs");
});

Check("same second never overwrites: (2), (3)", () =>
{
    var dir = TempRoot();
    var a = QuickCaptureFileWriter.Write(dir, "first", at);
    var b = QuickCaptureFileWriter.Write(dir, "second", at);
    var c = QuickCaptureFileWriter.Write(dir, "third", at);
    Assert(a.IsSuccess && b.IsSuccess && c.IsSuccess, "a write failed");
    Assert(Path.GetFileName(b.Value!) == "HyperWhisper 2026-12-07 09-04-05 (2).txt", b.Value!);
    Assert(Path.GetFileName(c.Value!) == "HyperWhisper 2026-12-07 09-04-05 (3).txt", c.Value!);
    Assert(File.ReadAllText(a.Value!) == "first", "the first capture was overwritten");
});

Check("empty transcript or folder is refused, nothing written", () =>
{
    var dir = Path.Combine(TempRoot(), "untouched");
    Assert(QuickCaptureFileWriter.Write(dir, "  ", at).IsFailure, "blank text was written");
    Assert(!Directory.Exists(dir), "the folder was created for nothing");
    Assert(QuickCaptureFileWriter.Write("", "text", at).IsFailure, "an empty folder was accepted");
});

Check("a folder path that is a file fails cleanly", () =>
{
    var file = Path.Combine(TempRoot(), "not-a-dir");
    File.WriteAllText(file, "x");
    var result = QuickCaptureFileWriter.Write(file, "text", at);
    Assert(result.IsFailure, "writing under a file succeeded");
    Assert(result.Error!.Contains("Quick Capture"), result.Error);
});

Check("concurrent writes in one second all land in distinct files", () =>
{
    var dir = TempRoot();
    var paths = new System.Collections.Concurrent.ConcurrentBag<string>();
    Parallel.For(0, 20, i =>
    {
        var r = QuickCaptureFileWriter.Write(dir, $"capture {i}", at);
        if (r.IsSuccess) paths.Add(r.Value!);
    });
    Assert(paths.Count == 20, $"{paths.Count}/20 writes succeeded");
    Assert(paths.Distinct().Count() == 20, "two writes shared a file");
});

Console.WriteLine($"{checks - failures}/{checks} tests passed");
return failures == 0 ? 0 : 1;

static string TempRoot()
{
    var dir = Path.Combine(Path.GetTempPath(), "hw-qc-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    return dir;
}

void Check(string name, Action body)
{
    checks++;
    try { body(); Console.WriteLine($"PASS {name}"); }
    catch (Exception ex) { failures++; Console.WriteLine($"FAIL {name}: {ex.Message}"); }
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
