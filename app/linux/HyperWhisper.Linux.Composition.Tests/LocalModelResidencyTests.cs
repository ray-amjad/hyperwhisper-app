using HyperWhisper.Data.Entities;
using HyperWhisper.Linux;
using HyperWhisper.LocalInference;
using HyperWhisper.ModelManagement;

/// <summary>When a local model comes into memory, and when it leaves it.</summary>
static class LocalModelResidencyTests
{
    public static async Task WhisperAsync()
    {
        using (var fixture = new WhisperTranscriberFixture(LocalWhisperBackend.Cpu, allowFallback: true, "Cpu: test"))
        {
            Check(!await fixture.Transcriber.PrewarmAsync("small"), "a model that is not there was loaded");
            Check(await fixture.Transcriber.PrewarmAsync("base") && fixture.Service.LoadCalls == 1, "the model was not loaded early");
            Check((await fixture.Transcriber.TranscribeAsync(fixture.AudioPath, "en")).IsSuccess && fixture.Service.LoadCalls == 1,
                "the dictation loaded the model a second time");
            Check(!await fixture.Transcriber.UnloadIfIdleAsync(TimeSpan.FromMinutes(10)) && fixture.Service.UnloadCalls == 0,
                "a model that was just used was freed");
            Check(await fixture.Transcriber.UnloadIfIdleAsync(TimeSpan.Zero) && fixture.Service.UnloadCalls == 1, "an idle model was kept");
            Check(!await fixture.Transcriber.UnloadIfIdleAsync(TimeSpan.Zero), "there was nothing left to free");
            Check((await fixture.Transcriber.TranscribeAsync(fixture.AudioPath, "en")).IsSuccess && fixture.Service.LoadCalls == 2,
                "the next dictation did not load the model again");
        }

        using (var damaged = new WhisperTranscriberFixture(LocalWhisperBackend.Vulkan, allowFallback: true, "Cpu: test"))
        {
            damaged.Service.Refuses = _ => true;
            Check(!(await damaged.Transcriber.TranscribeAsync(damaged.AudioPath, "en")).IsSuccess, "a damaged model transcribed");
            Check(LocalModelHealth.IsBroken(damaged.ModelPath), "the damaged model was not marked");
            damaged.Service.Refuses = null;
            Check(await damaged.Transcriber.PrewarmAsync("base") && !LocalModelHealth.IsBroken(damaged.ModelPath),
                "a model that loads stayed marked");
        }

        // whisper.cpp ends the process on some damaged files. The next start must not try the same file again.
        using (var fatal = new WhisperTranscriberFixture(LocalWhisperBackend.Cpu, allowFallback: true, "Cpu: test"))
        {
            var noted = false;
            fatal.Service.Refuses = _ => { noted = File.Exists(fatal.ModelPath + ".loading"); return false; };
            Check(await fatal.Transcriber.PrewarmAsync("base") && noted && !File.Exists(fatal.ModelPath + ".loading"),
                "the load left no note while it ran, or left one after it");
            await fatal.Transcriber.UnloadIfIdleAsync(TimeSpan.Zero);
            LeaveNote(fatal.ModelPath);
            Check(!await fatal.Transcriber.PrewarmAsync("base") && fatal.Service.LoadCalls == 1
                && LocalModelHealth.IsBroken(fatal.ModelPath), "the file that ended the app was loaded again at the next start");
            Check(!(await fatal.Transcriber.TranscribeAsync(fatal.AudioPath, "en")).IsSuccess && fatal.Service.LoadCalls == 1,
                "a dictation loaded the file that ended the app");
            File.WriteAllBytes(fatal.ModelPath, [1, 2]);
            await fatal.Transcriber.UnloadIfIdleAsync(TimeSpan.Zero);
            Check(await fatal.Transcriber.PrewarmAsync("base") && !LocalModelHealth.IsBroken(fatal.ModelPath),
                "a new download of the model was not tried");
        }

        // A graphics card that cannot hold the model says nothing about the file.
        using (var card = new WhisperTranscriberFixture(LocalWhisperBackend.Vulkan, allowFallback: true, "Cpu: test"))
        {
            card.Service.Refuses = options => options.Backend == LocalWhisperBackend.Vulkan;
            Check((await card.Transcriber.TranscribeAsync(card.AudioPath, "en")).IsSuccess
                && !LocalModelHealth.IsBroken(card.ModelPath), "a full graphics card was blamed on the model");
        }
        using (var strict = new WhisperTranscriberFixture(LocalWhisperBackend.Vulkan, allowFallback: false, "Cpu: test"))
        {
            strict.Service.Refuses = _ => true;
            Check(!await strict.Transcriber.PrewarmAsync("base") && !LocalModelHealth.IsBroken(strict.ModelPath),
                "without the processor's answer the model was called damaged");
        }
    }

    public static async Task MemoryPressureAsync()
    {
        const string calm = "some avg10=0.00 avg60=0.00 avg300=0.00 total=1\nfull avg10=0.00 avg60=0.00 avg300=0.00 total=1\n";
        static string Memory(int percent) => $"MemTotal:       16000000 kB\nMemFree: 1 kB\nMemAvailable:   {160_000 * percent} kB\n";
        foreach (var (meminfo, pressure, want) in new[]
        {
            (Memory(50), calm, LinuxMemoryLevel.Normal), (Memory(9), calm, LinuxMemoryLevel.Warning),
            (Memory(4), null, LinuxMemoryLevel.Critical),
            (Memory(50), calm.Replace("some avg10=0.00", "some avg10=12.50"), LinuxMemoryLevel.Warning),
            (Memory(50), calm.Replace("full avg10=0.00", "full avg10=12.50"), LinuxMemoryLevel.Critical),
            ("", "", LinuxMemoryLevel.Normal), ("", null, LinuxMemoryLevel.Normal),
        })
            Check(LinuxMemoryPressure.Classify(meminfo, pressure) == want, $"{pressure} was not {want}");

        var clock = new Clock();
        var free = 50;
        var busy = false;
        var speech = new List<TimeSpan>();
        var text = 0;
        var monitor = new LinuxMemoryPressure(() => (Memory(free), calm),
            idle => { speech.Add(idle); return Task.CompletedTask; }, () => { text++; return Task.CompletedTask; }, () => busy, clock);
        await monitor.CheckAsync();
        Check(speech.Count == 0, "enough memory freed a model");
        free = 9;
        await monitor.CheckAsync();
        Check(speech.SequenceEqual([TimeSpan.FromMinutes(10)]) && text == 0, "a warning may only free speech models idle for ten minutes");
        free = 4; busy = true;
        await monitor.CheckAsync();
        Check(speech.Count == 1, "a model was freed during a recording");
        busy = false;
        await monitor.CheckAsync();
        await monitor.CheckAsync();
        Check(speech.Count == 2 && speech[1] == TimeSpan.Zero && text == 1, "distress must free every idle model, once");
        clock.Now += TimeSpan.FromMinutes(5);
        await monitor.CheckAsync();
        Check(text == 2, "lasting distress must free again after five minutes");
        Check(await new LinuxMemoryPressure(() => throw new IOException(), _ => throw new InvalidOperationException(),
            () => throw new InvalidOperationException(), () => false).CheckAsync() == LinuxMemoryLevel.Normal, "an unreadable kernel file threw");
    }

    public static Task TextModelAsync()
    {
        Mode With(int kind, string? provider, string? file) =>
            new() { PostProcessingMode = kind, PostProcessingProvider = provider, LocalPostProcessingModel = file };
        Check(LinuxLocalPostProcessor.ModelFileFor(With(2, "local_llm", "gemma.gguf")) == "gemma.gguf", "the mode's text model was not found");
        Check(LinuxLocalPostProcessor.ModelFileFor(With(0, "local_llm", "gemma.gguf")) is null, "a mode without clean-up loads a text model");
        Check(LinuxLocalPostProcessor.ModelFileFor(With(2, "openai", "gemma.gguf")) is null, "a cloud clean-up loads a text model");
        Check(LinuxLocalPostProcessor.ModelFileFor(With(2, "local_llm", "../gemma.gguf")) is null, "a path outside the folder was taken");
        return Task.CompletedTask;
    }

    /// <summary>What a load leaves behind when native code ends the app in it.</summary>
    internal static void LeaveNote(string modelPath)
    {
        string note;
        using (LocalModelLoadGuard.Enter(modelPath)) note = File.ReadAllText(modelPath + ".loading");
        File.WriteAllText(modelPath + ".loading", note);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
