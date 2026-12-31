using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.Linux.Platform.Injection;

/// <summary>History's Show in Folder: FileManager1 first, then xdg-open on the folder, then an error.</summary>
static class FileRevealTests
{
    private const string Gdbus = "/usr/bin/gdbus";
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(5);

    public static Task EncodesTheUri()
    {
        Assert.Equal("file:///home/a/rec.wav", LinuxFileRevealService.ToFileUri("/home/a/rec.wav"));
        Assert.Equal("file:///a%20b/50%25%20%231%2C%20it%27s%20%22x%22%3F%5C.wav",
            LinuxFileRevealService.ToFileUri("/a b/50% #1, it's \"x\"?\\.wav"));
        Assert.Equal("file:///%C3%A9/%E9%8C%B2%E9%9F%B3%F0%9F%8E%99.wav", LinuxFileRevealService.ToFileUri("/é/録音🎙.wav"));
        return Task.CompletedTask;
    }

    public static Task SelectsTheFileThroughFileManager1() => WithRecording(async (file, opener) =>
    {
        var runner = new FakeDesktopCommandRunner(new ExternalProcessResult(0, "()\n"u8.ToArray()));
        var result = await new LinuxFileRevealService(runner, Gdbus, opener.Path, Grace).RevealAsync(file);
        Assert.True(result.IsSuccess);
        var call = runner.Calls.Single();
        Assert.Equal(Gdbus, call.Executable);
        Assert.Equal("call --session --dest org.freedesktop.FileManager1 --object-path /org/freedesktop/FileManager1 "
            + $"--method org.freedesktop.FileManager1.ShowItems ['{LinuxFileRevealService.ToFileUri(file)}'] ''",
            string.Join(' ', call.Arguments));
        Assert.True(!File.Exists(opener.Log));
    });

    public static Task FallsBackToTheFolder() => WithRecording(async (file, opener) =>
    {
        // No service on the bus, a service that never answers, a gdbus that cannot start, no gdbus.
        foreach (var outcome in new object?[] { new ExternalProcessResult(1, []), new TimeoutException("simulated"),
                     new System.ComponentModel.Win32Exception(2), null })
        {
            var runner = outcome is null ? new FakeDesktopCommandRunner() : new FakeDesktopCommandRunner(outcome);
            var result = await new LinuxFileRevealService(runner, outcome is null ? null : Gdbus, opener.Path, Grace).RevealAsync(file);
            Assert.True(result.IsSuccess);
            Assert.Equal(Path.GetDirectoryName(file)!, File.ReadAllText(opener.Log));
            File.Delete(opener.Log);
        }
    });

    public static Task ReportsWhenNothingOpens() => WithRecording(async (file, opener) =>
    {
        opener.Write("exit 3");
        foreach (var xdgOpen in new[] { opener.Path, "/nonexistent/xdg-open", null })
        {
            var runner = new FakeDesktopCommandRunner(new ExternalProcessResult(1, []));
            var result = await new LinuxFileRevealService(runner, Gdbus, xdgOpen, Grace).RevealAsync(file);
            Assert.True(result.IsFailure);
            Assert.Equal("file_reveal.failed", result.Error!.Code);
        }
    });

    public static Task ReportsAMissingFile() => WithRecording(async (file, opener) =>
    {
        File.Delete(file);
        var runner = new FakeDesktopCommandRunner();
        var result = await new LinuxFileRevealService(runner, Gdbus, opener.Path, Grace).RevealAsync(file);
        Assert.True(result.IsFailure);
        Assert.Equal(LinuxFileRevealService.MissingFileCode, result.Error!.Code);
        Assert.Equal(0, runner.Calls.Count);
        Assert.True(!File.Exists(opener.Log));
    });

    // xdg-open can stay in the foreground as the file manager itself; the wait ends, the process lives on.
    public static Task LeavesAForegroundFileManagerRunning() => WithRecording(async (file, opener) =>
    {
        opener.Write("sleep 1.5; printf done > \"$0.log\"");
        var result = await new LinuxFileRevealService(new FakeDesktopCommandRunner(), null, opener.Path,
            TimeSpan.FromMilliseconds(200)).RevealAsync(file);
        Assert.True(result.IsSuccess);
        Assert.True(!File.Exists(opener.Log));
        for (var waited = 0; waited < 10_000 && !File.Exists(opener.Log); waited += 100) await Task.Delay(100);
        Assert.True(File.Exists(opener.Log));
    });

    private sealed record Opener(string Path)
    {
        public string Log => Path + ".log";
        public void Write(string body)
        {
            File.WriteAllText(Path, $"#!/bin/sh\n{body}\n");
            File.SetUnixFileMode(Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static async Task WithRecording(Func<string, Opener, Task> run)
    {
        var root = Directory.CreateTempSubdirectory("hw-reveal-").FullName;
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "My recordings, #1 100%")).FullName;
            var file = Path.Combine(folder, "it's a \"tést\".wav");
            File.WriteAllText(file, "audio");
            var opener = new Opener(Path.Combine(root, "xdg-open"));
            opener.Write("printf %s \"$1\" > \"$0.log\"");
            await run(file, opener);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
