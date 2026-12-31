using HyperWhisper.Data.Entities;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.SharedCore;
using HyperWhisper.SpeechOutput;

/// <summary>Spoken breaks around the clean-up, filler words by the language heard, and the caret read at insert time.</summary>
static class DeliveryTextTests
{
    public static async Task RunAsync(string audioPath)
    {
        await SpokenBreaksSurviveCleanUp(audioPath);
        await CleanUpThatDidNotRunKeepsBreaks(audioPath);
        await PartsOnDifferentModelsNameNoModel();
        await FillersFollowTheLanguageHeard(audioPath);
        await CaretIsReadAtInsertTime(audioPath);
        await ScreenTextArrivesForTheCleanUp(audioPath);
        Console.WriteLine("PASS spoken breaks, filler language and insert-time caret");
    }

    private static Mode CleanUpMode() => new()
    {
        Name = "Clean", PostProcessingMode = 2, PostProcessingProvider = "local_llm", Language = "auto",
    };

    private static async Task SpokenBreaksSurviveCleanUp(string audioPath)
    {
        // The model would join the parts, so it must see each one alone.
        var cleanUp = new PartProcessor(text => PortablePostProcessingResult.Applied(
            text.ToUpperInvariant().Replace("\n", " ", StringComparison.Ordinal), "test"));
        var result = await RunAsync(audioPath, "first part new paragraph second part. New line. third", cleanUp, CleanUpMode());
        Assert.Equal("FIRST PART\n\nSECOND PART.\n\nTHIRD", result.Text);
        Assert.Equal("first part|second part.|third", string.Join("|", cleanUp.Seen));

        var one = new PartProcessor(text => PortablePostProcessingResult.Applied(text, "test"));
        await RunAsync(audioPath, "no break here", one, CleanUpMode());
        Assert.Equal("no break here", string.Join("|", one.Seen));

        // One failed part keeps its own words; the other parts stay cleaned.
        var half = new PartProcessor(text => text.StartsWith("one", StringComparison.Ordinal)
            ? PortablePostProcessingResult.Skipped(text, "postprocessing.failed", "test")
            : PortablePostProcessingResult.Applied(text.ToUpperInvariant(), "test"));
        Assert.Equal("one\n\nTWO", (await RunAsync(audioPath, "one new line two", half, CleanUpMode())).Text);
    }

    private static async Task CleanUpThatDidNotRunKeepsBreaks(string audioPath)
    {
        var failed = new PartProcessor(text => PortablePostProcessingResult.Skipped(text, "postprocessing.failed", "test"));
        var result = await RunAsync(audioPath, "one new line two", failed, CleanUpMode());
        Assert.Equal("one \n\n two", result.Text);
        Assert.True(result.PostProcessedText is null, "a failed clean-up was reported as one that ran");
    }

    private static async Task PartsOnDifferentModelsNameNoModel()
    {
        foreach (var (second, expected) in new[] { ("a", "a"), ("b", "") })
        {
            var result = await BreakPreservingPostProcessing.ProcessAsync(
                new PartProcessor(text => PortablePostProcessingResult.Applied(text, "test", text == "one" ? "a" : second)),
                "one new line two", CleanUpMode(), null, null);
            Assert.Equal(expected, result.Model);
        }
    }

    private static async Task FillersFollowTheLanguageHeard(string audioPath)
    {
        foreach (var (heard, expected) in new[]
        {
            ("en", "This works"), ("English", "This works"), ("en-US", "This works"),
            ("de", "um this works"), (null, "um this works"),
        })
        {
            var result = await RunAsync(audioPath, "um this works", null, new Mode { Name = "Auto", Language = "auto" }, heard);
            Assert.Equal(expected, result.Text);
        }
    }

    private static async Task CaretIsReadAtInsertTime(string audioPath)
    {
        var injection = new RecordingInjection();
        var reads = 0;
        using var workflow = new TranscriptionWorkflow(
            new OneFileRecorder(audioPath), new OneDevice(), new HeardTranscriber("Hello there", "en"), new MemoryHistory(),
            textInjection: injection);
        workflow.RefreshDevices();
        await workflow.StartRecordingAsync();
        await workflow.StopAndTranscribeAsync(new TranscriptionWorkflowRequest(
            Language: "en",
            OutputOptions: new SpeechOutputProcessingOptions(AutocapitalizeInsert: true, AppendTrailingSpace: false),
            CursorContext: PortableCursorContext.StartOfSentence)
        {
            ReadCursorContext = _ => { reads++; return ValueTask.FromResult(PortableCursorContext.MidSentence); },
        });
        Assert.Equal("hello there", injection.Text);
        Assert.Equal(1, reads);
    }

    /// <summary>The screen is read while the user speaks. A read that fails leaves the rest of the context.</summary>
    private static async Task ScreenTextArrivesForTheCleanUp(string audioPath)
    {
        var app = new ApplicationContextSnapshot { ProcessName = "editor" };
        foreach (var (read, expected) in new (Func<string?>, string?)[]
        {
            (() => "words on the screen", "words on the screen"), (() => null, null), (() => throw new IOException("no screen"), null),
        })
        {
            var cleanUp = new ContextProcessor();
            using var workflow = new TranscriptionWorkflow(
                new UnusedRecorder(), new EmptyDevices(), new HeardTranscriber("hello", "en"), new MemoryHistory(), cleanUp);
            var result = await workflow.TranscribeFileAsync(audioPath, new TranscriptionWorkflowRequest(
                SelectedMode: CleanUpMode(), ApplicationContext: app)
            {
                ReadScreenText = _ => ValueTask.FromResult(read()),
            });
            Assert.True(result.IsSuccess, result.Failure?.Message ?? "no text");
            Assert.Equal("editor", cleanUp.Context?.ProcessName);
            Assert.Equal(expected, cleanUp.Context?.ScreenOcrText);
        }
    }

    private sealed class ContextProcessor : ITranscriptionPostProcessor
    {
        public ApplicationContextSnapshot? Context { get; private set; }
        public Task<PortablePostProcessingResult> ProcessAsync(string transcript, Mode mode, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("the context was left out");
        public Task<PortablePostProcessingResult> ProcessAsync(string transcript, Mode mode, ApplicationContextSnapshot? applicationContext,
            CancellationToken cancellationToken = default)
        {
            Context = applicationContext;
            return Task.FromResult(PortablePostProcessingResult.Applied(transcript, "test"));
        }
    }

    private static async Task<PortableTranscriptionResult> RunAsync(
        string audioPath, string heardText, ITranscriptionPostProcessor? cleanUp, Mode mode, string? language = "en")
    {
        using var workflow = new TranscriptionWorkflow(
            new UnusedRecorder(), new EmptyDevices(), new HeardTranscriber(heardText, language), new MemoryHistory(), cleanUp);
        var result = await workflow.TranscribeFileAsync(audioPath, new TranscriptionWorkflowRequest(SelectedMode: mode));
        Assert.True(result.IsSuccess, result.Failure?.Message ?? "no text");
        return result;
    }

    private sealed class PartProcessor(Func<string, PortablePostProcessingResult> answer) : ITranscriptionPostProcessor
    {
        public List<string> Seen { get; } = [];
        public Task<PortablePostProcessingResult> ProcessAsync(string transcript, Mode mode, CancellationToken cancellationToken = default)
        {
            Seen.Add(transcript);
            return Task.FromResult(answer(transcript));
        }
    }

    private sealed class HeardTranscriber(string text, string? language) : IRecordedAudioTranscriber
    {
        public TranscriptionBackendCapability Capability { get; } = new(true, "test");
        public Task<PortableTranscriptionResult> TranscribeAsync(string audioPath, string? _, CancellationToken cancellationToken = default) =>
            Task.FromResult(PortableTranscriptionResult.Success(text, "test") with { DetectedLanguage = language });
    }

    private sealed class RecordingInjection : ITextInjectionService
    {
        public string? Text { get; private set; }
        public bool IsCapturedTargetAvailable => true;
        public void CaptureTarget() { }
        public void StartSession() { }
        public void EndSession() { }
        public void CancelPendingClipboardRestore() { }
        public void ScheduleClipboardRestore(TimeSpan delay) { }
        public ValueTask<PlatformResult> RestoreClipboardImmediatelyAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(PlatformResult.Success());
        public ValueTask<PlatformResult> CopyToClipboardAsync(string text, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(PlatformResult.Success());
        public ValueTask<TextInjectionOutcome> InjectTranscriptAsync(string text, CancellationToken cancellationToken = default)
        {
            Text = text;
            return ValueTask.FromResult(TextInjectionOutcome.Pasted);
        }
        public void Dispose() { }
    }

    private sealed class OneFileRecorder(string path) : IAudioRecorder
    {
        public event EventHandler<float>? AudioLevelChanged { add { } remove { } }
        public bool IsRecording { get; private set; }
        public TimeSpan Duration => TimeSpan.FromSeconds(1.5);
        public PlatformResult Start(AudioRecordingOptions options)
        {
            IsRecording = true;
            return PlatformResult.Success();
        }
        public PlatformResult<string> Stop()
        {
            IsRecording = false;
            return PlatformResult<string>.Success(path);
        }
        public void Dispose() { }
    }

    private sealed class OneDevice : IAudioInputDeviceService
    {
        public event EventHandler? DevicesChanged { add { } remove { } }
        public PlatformResult<IReadOnlyList<AudioInputDevice>> GetAvailableDevices() =>
            PlatformResult<IReadOnlyList<AudioInputDevice>>.Success([new AudioInputDevice("test", "Test microphone", true)]);
        public void Dispose() { }
    }
}
