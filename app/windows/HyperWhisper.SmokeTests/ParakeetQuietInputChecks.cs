// PARAKEET: A VERY QUIET RECORDING REACHES THE DAEMON RAISED (issue #3199)
//
// FLEURS English clips peaking at -28 to -50 dBFS made the daemon's Silero VAD miss
// their openings and Qwen3 drop 8 of 20 as silence. The fix sends the daemon a copy
// raised to -1 dBFS. These checks drive the real TranscribeAsync against a fake warm
// daemon whose stdin reads the WAV each request names, at the moment it is sent (the
// copy is deleted when the request ends), and whose stdout answers from a pipe. They
// reach the service only through fields and TranscribeAsync, which predate the fix,
// so on a build without it they compile and fail on the level the daemon was sent.

using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using HyperWhisper.Services;

namespace HyperWhisper.SmokeTests;

internal static class ParakeetQuietInputChecks
{
    public static void RunAll(Action<string, Action> run)
    {
        run("Parakeet: a WAV peaking at -40 dBFS reaches the daemon raised to about -1 dBFS; the original is untouched and the copy removed (#3199)",
            () => OffContext(QuietRecordingIsRaisedAsync));
        run("Parakeet: a WAV peaking at -6 dBFS reaches the daemon as the file itself, unchanged (#3199)",
            () => OffContext(NormalRecordingPassesThroughAsync));
        run("Parakeet: a -40 dBFS recording of breath-like noise with no voice reaches the daemon as the file itself, not raised (#3199)",
            () => OffContext(QuietNoiseIsNotRaisedAsync));
    }

    private static void OffContext(Func<Task> check) => Task.Run(check).GetAwaiter().GetResult();

    private static async Task QuietRecordingIsRaisedAsync()
    {
        var dir = NewScratchFolder("quiet");
        try
        {
            var audio = WriteToneWav(dir, "quiet.wav", peak: 0.01f); // -40 dBFS
            var originalBytes = File.ReadAllBytes(audio);
            var sent = await TranscribeOnFakeDaemonAsync(audio);

            var db = 20 * Math.Log10(sent.Peak);
            Assert(db > -1.5 && db <= -0.9,
                $"the daemon was sent a WAV peaking at {db:F1} dBFS; a -40 dBFS recording must reach it raised to about -1 dBFS (#3199)");
            Assert(sent.Path != audio, "the daemon was sent the user's own recording, not a raised copy");
            Assert(sent.Length == originalBytes.Length, $"the raised copy is {sent.Length} bytes, the recording {originalBytes.Length}");
            Assert(File.ReadAllBytes(audio).AsSpan().SequenceEqual(originalBytes), "the user's recording was modified");
            Assert(!File.Exists(sent.Path), "the raised copy was left behind after the request finished");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static async Task NormalRecordingPassesThroughAsync()
    {
        var dir = NewScratchFolder("normal");
        try
        {
            var audio = WriteToneWav(dir, "normal.wav", peak: 0.5f); // -6 dBFS
            var sent = await TranscribeOnFakeDaemonAsync(audio);

            Assert(sent.Path == audio, $"a normal-level recording was sent as a copy ({sent.Path})");
            Assert(Math.Abs(sent.Peak - 0.5f) < 0.001f, $"a normal-level recording reached the daemon at peak {sent.Peak:F4}, not 0.5");
            Assert(File.Exists(audio), "the user's recording was deleted");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static async Task QuietNoiseIsNotRaisedAsync()
    {
        // Both models invent words ("Yeah.", "A system.") on breath at speech level;
        // a quiet breath-only recording must not be raised into that range.
        var dir = NewScratchFolder("noise");
        try
        {
            var random = new Random(3199);
            var samples = new byte[48_000 * 2];
            for (var i = 0; i < 48_000; i++)
            {
                var envelope = Math.Pow(Math.Sin(Math.PI * (i % 16_000) / 16_000.0), 2);
                var value = (short)Math.Round(0.01 * 32767 * envelope * (random.NextDouble() * 2 - 1));
                BinaryPrimitives.WriteInt16LittleEndian(samples.AsSpan(i * 2), value);
            }
            var audio = Path.Combine(dir, "breaths.wav");
            using (var writer = new NAudio.Wave.WaveFileWriter(audio, new NAudio.Wave.WaveFormat(16000, 16, 1)))
            {
                writer.Write(samples, 0, samples.Length);
            }

            var sent = await TranscribeOnFakeDaemonAsync(audio);
            Assert(sent.Path == audio, $"a voiceless -40 dBFS recording was sent as a raised copy (peak {20 * Math.Log10(sent.Peak):F1} dBFS)");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>One TranscribeAsync on a fake warm daemon; returns what its stdin was sent.</summary>
    private static async Task<SentAudio> TranscribeOnFakeDaemonAsync(string audio)
    {
        var service = new ParakeetTranscriptionService();
        var stdin = new RecordingStdin();
        var stdout = new System.IO.Pipelines.Pipe();
        var daemonStdout = new StreamWriter(stdout.Writer.AsStream()) { AutoFlush = true };
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "ping.exe",
            ArgumentList = { "-n", "600", "127.0.0.1" },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("could not start the fake daemon process");

        SetField(service, "_daemonProcess", process);
        SetField(service, "_stdinWriter", new StreamWriter(stdin, new UTF8Encoding(false)));
        SetField(service, "_stdoutReader", new StreamReader(stdout.Reader.AsStream()));
        SetField(service, "_loadedModelId", "parakeet-v3");
        SetField(service, "_lastLanguage", "auto");
        SetField(service, "_isReady", true);
        try
        {
            await daemonStdout.WriteLineAsync("{\"text\":\"heard\",\"duration_ms\":1}");
            var text = await service.TranscribeAsync(audio).WaitAsync(TimeSpan.FromSeconds(20));
            Assert(text == "heard", $"the transcription returned '{text}', not the daemon's reply");
            Assert(stdin.Requests.Count == 1, $"the daemon got {stdin.Requests.Count} requests, not 1");
            return stdin.Requests[0];
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            service.DisposeModel();
        }
    }

    private sealed record SentAudio(string Path, float Peak, long Length);

    /// <summary>
    /// The daemon's stdin: each request line is parsed as the daemon would, and the WAV
    /// it names is read there and then, before the service can delete a copy.
    /// </summary>
    private sealed class RecordingStdin : Stream
    {
        private readonly List<byte> _line = new();

        public List<SentAudio> Requests { get; } = new();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            foreach (var b in buffer)
            {
                if (b == (byte)'\n')
                {
                    var json = Encoding.UTF8.GetString(_line.ToArray()).Trim();
                    _line.Clear();
                    if (json.Length == 0) continue;
                    using var doc = JsonDocument.Parse(json);
                    if (!doc.RootElement.TryGetProperty("audio_path", out var p)) continue;
                    var path = p.GetString()!;
                    Requests.Add(new SentAudio(path, Pcm16Peak(path), new FileInfo(path).Length));
                }
                else
                {
                    _line.Add(b);
                }
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>A 2 s 300 Hz tone, 16 kHz mono 16-bit PCM, as the recorder writes it.</summary>
    private static string WriteToneWav(string dir, string name, float peak)
    {
        var path = Path.Combine(dir, name);
        using var writer = new NAudio.Wave.WaveFileWriter(path, new NAudio.Wave.WaveFormat(16000, 16, 1));
        var samples = new byte[32_000 * 2];
        for (var i = 0; i < 32_000; i++)
        {
            var value = (short)Math.Round(peak * 32767 * Math.Sin(i * 2 * Math.PI * 300 / 16_000));
            BinaryPrimitives.WriteInt16LittleEndian(samples.AsSpan(i * 2), value);
        }
        writer.Write(samples, 0, samples.Length);
        return path;
    }

    /// <summary>The peak (full scale 1.0) of a 16-bit PCM WAV's data chunk.</summary>
    private static float Pcm16Peak(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var offset = 12;
        while (offset + 8 <= bytes.Length)
        {
            var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4));
            if (bytes.AsSpan(offset, 4).SequenceEqual("data"u8))
            {
                float peak = 0;
                var end = Math.Min(bytes.Length, offset + 8 + size);
                for (var i = offset + 8; i + 2 <= end; i += 2)
                    peak = Math.Max(peak, Math.Abs(BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i)) / 32768f));
                return peak;
            }
            offset += 8 + size + (size & 1);
        }
        throw new InvalidOperationException($"no data chunk in {path}");
    }

    private static void SetField(ParakeetTranscriptionService service, string name, object? value) =>
        (typeof(ParakeetTranscriptionService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"ParakeetTranscriptionService.{name} is gone; update this check"))
        .SetValue(service, value);

    private static string NewScratchFolder(string name)
    {
        var folder = Path.Combine(Path.GetTempPath(), "HyperWhisper.SmokeTests", $"parakeet-3199-{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
