// TRANSCRIBE FILE: VIDEO, FLAC, AIFF AND OGG (macOS parity)
//
// Drives the real decoders and the real Media Foundation MP3 encoder. AIFF files are
// written here. NAudio writes no FLAC, no Ogg and no video, so Fixtures/import-* are tiny ffmpeg
// files, all made with "-fflags +bitexact -map_metadata -1":
//   import-tone.flac    -f lavfi -i sine=frequency=440:sample_rate=8000:duration=2.15 -af volume=2
//   import-tone.mp4/mov the same sine at 16 kHz, plus
//                       -f lavfi -i testsrc=size=64x64:rate=5:duration=2.15 -c:v libx264 -c:a aac -b:a 24k
//   import-silent.mp4   the testsrc video alone
//   import-tone-vorbis/opus.ogg the same sine: 44.1 kHz stereo (pan=stereo|c0=c0|c1=c0) -c:a libvorbis -q:a 0,
//                       and 48 kHz mono -c:a libopus -b:a 24k

using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using HyperWhisper.Data;
using HyperWhisper.Data.Entities;
using HyperWhisper.Localization;
using HyperWhisper.Models;
using HyperWhisper.Services;
using HyperWhisper.Services.Transcription;
using HyperWhisper.Utilities;
using HyperWhisper.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace HyperWhisper.SmokeTests;

internal static class VideoAndLosslessImportChecks
{
    private const double FixtureSeconds = 2.15;
    private const double FixturePeak = 0.25;
    private const long NoLimit = long.MaxValue;

    public static void RunAll(Action<string, Action> run)
    {
        run("import: FLAC, Ogg, MP4 and MOV convert to a 16 kHz mono WAV and to an MP3 with the same audio", () => InFolder(folder =>
        {
            foreach (var name in new[] { "import-tone.flac", "import-tone-vorbis.ogg", "import-tone-opus.ogg", "import-tone.mp4", "import-tone.mov" })
            {
                AssertConverts(Fixture(folder, name), FixtureSeconds, FixturePeak);
            }

            // Extensions are matched in any case. .m4v is an MP4 and .opus an Ogg by another name.
            var renamed = Path.Combine(folder, "RENAMED.M4V");
            File.Copy(Fixture(folder, "import-tone.mp4"), renamed);
            AssertConverts(renamed, FixtureSeconds, FixturePeak);
            var opus = Path.Combine(folder, "RENAMED.OPUS");
            File.Copy(Fixture(folder, "import-tone-opus.ogg"), opus);
            AssertConverts(opus, FixtureSeconds, FixturePeak);
        }));

        run("import: AIFF at 8, 16 and 24 bit converts whole, an odd sound chunk with its pad byte included", () => InFolder(folder =>
        {
            foreach (var (bits, channels, extension) in new[] { (16, 2, ".aiff"), (24, 1, ".aif"), (24, 2, ".aiff"), (8, 1, ".aiff") })
            {
                // An odd frame count: 24-bit and 8-bit mono then end in a pad byte.
                var path = Path.Combine(folder, $"tone-{bits}-{channels}{extension}");
                WriteAiff(path, 44100, channels, bits, frames: 44100 + 22051);
                AssertConverts(path, 66151 / 44100.0, 0.5);
            }
        }));

        run("import: a video without an audio track says so; a file that is not media says it is damaged", () => InFolder(folder =>
        {
            Assert(FileTranscriptionService.VideoNoAudioMessage != "errors.videoNoAudio", "errors.videoNoAudio is missing from Strings.resx");
            AssertFails(Fixture(folder, "import-silent.mp4"), FileTranscriptionService.VideoNoAudioMessage);

            foreach (var extension in new[] { ".mp4", ".mov", ".m4v", ".flac", ".aiff", ".ogg", ".opus" })
            {
                var text = Path.Combine(folder, "notes" + extension);
                File.WriteAllText(text, string.Concat(Enumerable.Repeat("These are notes, not media. ", 200)));
                AssertFails(text, FileTranscriptionService.UnreadableAudioMessage);
            }

            var noAudioStream = new COMException("no such stream", unchecked((int)0xC00D36B3));
            var notMedia = new COMException("unsupported", unchecked((int)0xC00D36C4));
            Assert(FileTranscriptionService.IsVideoWithoutAudio("a.MOV", noAudioStream), "a silent .mov was not recognised");
            Assert(!FileTranscriptionService.IsVideoWithoutAudio("a.flac", noAudioStream), "a FLAC was called a video");
            Assert(!FileTranscriptionService.IsVideoWithoutAudio("a.mov", notMedia), "a text file was called a silent video");
        }));

        run("import: cancelling the MP3 encode throws OperationCanceledException and leaves no temp file", () => InFolder(folder =>
        {
            // An hour at 16 kHz: long enough to cancel inside the encode.
            var path = Path.Combine(folder, "long.aiff");
            WriteAiff(path, 16000, 1, 16, frames: 16000 * 3600);
            var before = TempFiles();

            using var early = new CancellationTokenSource();
            early.Cancel();
            Assert(IsCancelled(() => FileTranscriptionService.ConvertToUploadMp3Async(path, NoLimit, early.Token)),
                "a conversion cancelled before it started did not throw OperationCanceledException");

            using var midway = new CancellationTokenSource();
            var conversion = Task.Run(() => FileTranscriptionService.ConvertToUploadMp3Async(path, NoLimit, midway.Token));
            Assert(SpinWait.SpinUntil(() => conversion.IsCompleted || TempFiles().Except(before).Any(), 20000), "the encode never started");
            Assert(!conversion.IsCompleted, "the encode ended before it could be cancelled");
            midway.Cancel();
            Assert(IsCancelled(() => conversion), "a conversion cancelled mid-encode did not throw OperationCanceledException");
            AssertNoNewTempFiles(before);
        }));

        run("import: a converted type is measured after the conversion, the others before it", () => InFolder(folder =>
        {
            const long limit = 25L * 1024 * 1024;
            foreach (var name in new[] { "a.mp4", "a.mov", "a.m4v", "a.flac", "a.aiff", "a.AIF", "a.ogg", "a.opus" })
                Assert(FileTranscriptionService.MaxSourceBytes(name, limit) == long.MaxValue, $"{name} is refused for its own size");
            foreach (var name in new[] { "a.wav", "a.mp3", "a.M4A" })
                Assert(FileTranscriptionService.MaxSourceBytes(name, limit) == limit, $"{name} lost the provider's limit");

            var before = TempFiles();
            var result = Detached(() => FileTranscriptionService.ConvertToUploadMp3Async(Fixture(folder, "import-tone.mp4"), 1000));
            Assert(result.IsFailure && result.Error == Loc.S("errors.fileTooLarge", ByteSizeFormatter.FormatDecimal(1000)),
                $"an MP3 over the limit gave '{result.Value ?? result.Error}'");
            AssertNoNewTempFiles(before);
        }));

        run("import: a cloud Mode saves and uploads the MP3 of a video larger than its limit, and never the video", () => InFolder(folder =>
        {
            DatabaseInitializer.InitializeAsync().GetAwaiter().GetResult();
            var video = Fixture(folder, "import-tone.mp4");
            PadWithFreeBox(video, 26L * 1024 * 1024); // over OpenAI's 25 MB
            var videoBytes = new FileInfo(video).Length;
            var before = TempFiles();

            var mode = new Mode { Id = Guid.NewGuid(), ProviderType = "cloud", CloudProvider = "openai" };
            mode.Name = $"VideoImport {mode.Id:N}";
            using var shortcuts = new KeyboardShortcutService();
            using var pushToTalk = new PushToTalkMonitor();
            // This view model has no orchestrator, so the job fails where the upload would
            // start. What it saved by then is the file it would have uploaded.
            var vm = ScriptGuardPorts.NewDictationViewModel(shortcuts, pushToTalk, recorder: null, mode);
            var toasts = new List<string>();
            vm.ShowErrorToastRequested += (_, e) => toasts.Add(e.Message);
            vm.ShowFileDialogOverride = dialog =>
            {
                dialog.FileName = video;
                return true;
            };

            Transcript? row = null;
            try
            {
                vm.TranscribeFileWithModeAsync(mode).Wait(TimeSpan.FromSeconds(60));
                using (var db = new HyperWhisperDbContext())
                {
                    row = db.Transcripts.AsNoTracking().SingleOrDefault(saved => saved.Mode == mode.Name);
                }

                Assert(row != null, $"the video never reached the upload; toasts [{string.Join(" | ", toasts)}]");
                var saved = row!.AudioFilePath!;
                Assert(Path.GetExtension(saved) == ".mp3" && File.Exists(saved), $"History saved '{Path.GetFileName(saved)}'");
                Assert(new FileInfo(saved).Length < 100_000, $"the saved audio is {new FileInfo(saved).Length:N0} bytes");
                Assert(File.Exists(video) && new FileInfo(video).Length == videoBytes, "the import touched the user's video");
                Assert(Math.Abs(row.Duration - FixtureSeconds) < 0.25, $"the row says {row.Duration} s");
                AssertNoNewTempFiles(before);

                using (var playback = AudioFileDecoder.Open(saved)) // what History playback opens
                {
                    AssertAudio(playback, FixtureSeconds, FixturePeak, "History playback");
                }

                AssertRetrySends(saved, "openai", ".mp3");
                AssertRetrySends(saved, "meta", ".wav"); // Muse takes only WAV
                AssertNoNewTempFiles(before);
            }
            finally
            {
                if (row != null) HistoryService.Instance.DeleteTranscript(row.Id);
            }

            Assert(!File.Exists(row!.AudioFilePath), "deleting the row left its MP3 behind");
        }));

        run("import: an MP3 the app made keeps its type in History, is not stored as M4A, and can be deleted from %TEMP%", () =>
        {
            Assert(HistoryService.SavedAudioExtension("made.mp3") == ".mp3", "the app's MP3 lost its type");
            Assert(HistoryService.SavedAudioExtension("recording.wav") == ".wav", "a recording is not a .wav");
            Assert(HistoryService.SavedAudioExtension("THEIRS.M4A") == ".m4a", "a user's own file lost its type (#3268)");
            Assert(HistoryService.SavedAudioExtension("theirs.flac") == ".wav", "a FLAC copy changed how it is saved");
            Assert(!MainViewModel.ShouldConvertImportedAudioToM4A(true, "made.mp3", "history.mp3"), "Store-as-M4A re-encodes the MP3");

            // SaveAudioFile falls back to the temp path when the recordings folder fails.
            Assert(HistoryService.IsTempRecordingFallbackFile(Path.Combine(Path.GetTempPath(), "hyperwhisper_converted_1.mp3")),
                "a fallback MP3 would stay behind when its row is deleted");
            Assert(!HistoryService.IsTempRecordingFallbackFile(Path.Combine(Path.GetTempPath(), "hyperwhisper_1.mp3")),
                "an MP3 the app did not make is trusted");

            Mode Local(string engine) => new() { ProviderType = "local", LocalEngine = engine };
            Assert(FileTranscriptionService.RetryNeedsWav(Local("parakeet"), "made.mp3"), "Parakeet would get an MP3 it cannot read");
            Assert(!FileTranscriptionService.RetryNeedsWav(Local("parakeet"), "recording.wav"), "a WAV is converted again");
            Assert(!FileTranscriptionService.RetryNeedsWav(Local("whisper"), "made.mp3"), "Whisper decodes an MP3 itself");
        });
    }

    // =========================================================================
    // ASSERTIONS
    // =========================================================================

    private static void AssertConverts(string source, double seconds, double peak)
    {
        var name = Path.GetFileName(source);
        var sourceBytes = File.ReadAllBytes(source);
        var before = TempFiles();
        foreach (var (extension, result) in new[]
                 {
                     (".wav", Detached(() => FileTranscriptionService.ConvertToWhisperFormatAsync(source))),
                     (".mp3", Detached(() => FileTranscriptionService.ConvertToUploadMp3Async(source, NoLimit))),
                 })
        {
            Assert(result.IsSuccess, $"{name} to {extension} failed: {result.Error}");
            var converted = result.Value!;
            try
            {
                Assert(Path.GetExtension(converted) == extension, $"{name} converted to '{Path.GetFileName(converted)}'");
                using var decoded = AudioFileDecoder.Open(converted);
                AssertAudio(decoded, seconds, peak, $"{name} to {extension}");
            }
            finally
            {
                File.Delete(converted);
            }
        }

        AssertNoNewTempFiles(before);
        Assert(File.ReadAllBytes(source).AsSpan().SequenceEqual(sourceBytes), $"{name} was changed");
    }

    /// <summary>16 kHz mono, the right length, and a steady tone from start to end.</summary>
    private static void AssertAudio(DecodedAudioFile audio, double seconds, double peak, string label)
    {
        Assert(audio.WaveFormat is { SampleRate: 16000, Channels: 1 }, $"{label}: {audio.WaveFormat}");
        // AAC and MP3 frames pad the ends by up to about 0.1 s each.
        Assert(Math.Abs(audio.TotalTime.TotalSeconds - seconds) < 0.25, $"{label}: reports {audio.TotalTime.TotalSeconds} s, expected {seconds}");

        var samples = new List<float>();
        var buffer = new float[4096];
        int read;
        while ((read = audio.Samples.Read(buffer, 0, buffer.Length)) > 0) samples.AddRange(buffer.Take(read));
        Assert(Math.Abs((samples.Count / 16000.0) - seconds) < 0.25, $"{label}: holds {samples.Count / 16000.0} s, expected {seconds}");

        var expected = peak / Math.Sqrt(2);
        for (var tenth = 1; tenth < 9; tenth++)
        {
            var part = samples.Skip(samples.Count * tenth / 10).Take(samples.Count / 10);
            var rms = Math.Sqrt(part.Average(sample => (double)sample * sample));
            Assert(Math.Abs(rms - expected) < expected * 0.2, $"{label}: RMS {rms:F3} at {tenth}/10, expected {expected:F3}");
        }
    }

    private static void AssertFails(string source, string message)
    {
        var before = TempFiles();
        foreach (var (target, result) in new[]
                 {
                     ("WAV", Detached(() => FileTranscriptionService.ConvertToWhisperFormatAsync(source))),
                     ("MP3", Detached(() => FileTranscriptionService.ConvertToUploadMp3Async(source, NoLimit))),
                 })
        {
            Assert(result.IsFailure && result.Error == message,
                $"{Path.GetFileName(source)} to {target} gave '{result.Value ?? result.Error}', expected '{message}'");
        }

        AssertNoNewTempFiles(before);
    }

    private static void AssertRetrySends(string saved, string provider, string expectedExtension)
    {
        string? sent = null;
        var sentExists = false;
        Guid? sentId = null;
        var recordingId = Guid.NewGuid();
        var handler = new TranscriptionRetryHandler(
            (path, _, _, _, _, _, id) =>
            {
                (sent, sentExists, sentId) = (path, File.Exists(path), id);
                return Task.FromResult(new TranscriptionResult("words", "words", "Retry"));
            },
            _ => { });
        var row = new TranscriptViewModel(new Transcript { Id = Guid.NewGuid(), AudioFilePath = saved, Status = TranscriptStatus.Failed, RecordingId = recordingId });
        handler.RetryTranscriptionAsync(row, new Mode { Name = "Retry", ProviderType = "cloud", CloudProvider = provider })
            .GetAwaiter().GetResult();
        Assert(Path.GetExtension(sent) == expectedExtension && sentExists, $"a {provider} retry sent '{Path.GetFileName(sent)}'");
        Assert(sentId == recordingId, $"a {provider} retry lost the recording ID");
        Assert(File.Exists(saved), $"a {provider} retry deleted the saved audio");
    }

    private static HashSet<string> TempFiles() =>
        Directory.EnumerateFiles(Path.GetTempPath(), "hyperwhisper_converted_*").ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static void AssertNoNewTempFiles(HashSet<string> before)
    {
        var left = TempFiles().Except(before).ToList();
        Assert(left.Count == 0, $"left {string.Join(", ", left.Select(Path.GetFileName))} in %TEMP%");
    }

    private static bool IsCancelled(Func<Task> conversion)
    {
        try
        {
            Task.Run(conversion).GetAwaiter().GetResult();
            return false;
        }
        catch (OperationCanceledException)
        {
            return true;
        }
    }

    // =========================================================================
    // FIXTURES
    // =========================================================================

    private static string Fixture(string folder, string name)
    {
        var copy = Path.Combine(folder, name);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", name), copy, overwrite: true);
        return copy;
    }

    /// <summary>Grows an MP4 with a trailing "free" box, which players skip.</summary>
    private static void PadWithFreeBox(string path, long totalBytes)
    {
        using var stream = new FileStream(path, FileMode.Open);
        var box = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)(totalBytes - stream.Length));
        Encoding.ASCII.GetBytes("free").CopyTo(box, 4);
        stream.Seek(0, SeekOrigin.End);
        stream.Write(box);
        stream.SetLength(totalBytes);
    }

    /// <summary>A 440 Hz tone at half scale, as a plain big-endian PCM AIFF.</summary>
    private static void WriteAiff(string path, int sampleRate, int channels, int bits, int frames)
    {
        var bytesPerSample = bits / 8;
        var soundBytes = frames * channels * bytesPerSample;
        var pad = soundBytes % 2;

        using var stream = new BufferedStream(new FileStream(path, FileMode.CreateNew), 1 << 20);
        void Text(string value) => stream.Write(Encoding.ASCII.GetBytes(value));
        void Big(long value, int bytes)
        {
            for (var shift = (bytes - 1) * 8; shift >= 0; shift -= 8) stream.WriteByte((byte)(value >> shift));
        }

        Text("FORM");
        Big(4 + 26 + 16 + soundBytes + pad, 4);
        Text("AIFF");
        Text("COMM");
        Big(18, 4);
        Big(channels, 2);
        Big(frames, 4);
        Big(bits, 2);
        // The rate as an 80-bit extended float: the exponent, then the normalised mantissa.
        var exponent = (int)Math.Log2(sampleRate);
        Big(16383 + exponent, 2);
        Big((long)((ulong)sampleRate << (63 - exponent)), 8);
        Text("SSND");
        Big(8 + soundBytes, 4);
        Big(0, 8);
        var scale = 0.5 * ((1L << (bits - 1)) - 1);
        for (var frame = 0; frame < frames; frame++)
        {
            var sample = (long)Math.Round(scale * Math.Sin(2 * Math.PI * 440 * frame / sampleRate));
            for (var channel = 0; channel < channels; channel++) Big(sample, bytesPerSample);
        }

        if (pad == 1) stream.WriteByte(0);
    }

    /// <summary>
    /// Runs on the pool: an earlier case leaves a WPF SynchronizationContext on this thread
    /// that nothing pumps, so blocking on an await here would hang.
    /// </summary>
    private static T Detached<T>(Func<Task<T>> work) => Task.Run(work).GetAwaiter().GetResult();

    private static void InFolder(Action<string> check)
    {
        var folder = Path.Combine(Path.GetTempPath(), "HyperWhisper.SmokeTests", $"import-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            check(folder);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            try { Directory.Delete(folder, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
