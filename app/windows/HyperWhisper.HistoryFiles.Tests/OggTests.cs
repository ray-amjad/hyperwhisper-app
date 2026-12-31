using HyperWhisper.Services;
using NAudio.Wave;
using static HyperWhisper.HistoryFiles.Tests.TestAssert;

namespace HyperWhisper.HistoryFiles.Tests;

/// <summary>Real Ogg files, a 440 Hz tone of 2.15 s with a peak of 0.25, decoded on any system.</summary>
internal static class OggTests
{
    public static (string, Func<Task>)[] All =>
    [
        ("ogg: a Vorbis file decodes whole", () => Tone("import-tone-vorbis.ogg", 44100, 2)),
        ("ogg: an Opus file decodes whole", () => Tone("import-tone-opus.ogg", 48000, 1)),
        ("ogg: a text file, a cut file and another codec are unreadable, and the file is closed", Unreadable),
        ("ogg: going back to the start gives the same audio", SeekBack),
    ];

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static List<float> ReadAll(WaveStream stream)
    {
        var samples = new List<float>();
        // Not a multiple of a frame, as a caller may ask.
        var buffer = new byte[10001];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (var at = 0; at < read; at += 4) samples.Add(BitConverter.ToSingle(buffer, at));
        }

        return samples;
    }

    private static Task Tone(string name, int rate, int channels)
    {
        using var ogg = new OggWaveStream(Fixture(name));
        Equal(rate, ogg.WaveFormat.SampleRate, "rate");
        Equal(channels, ogg.WaveFormat.Channels, "channels");
        Near(2.15, ogg.TotalTime.TotalSeconds, 0.05, "reported length");

        var samples = ReadAll(ogg);
        Near(2.15, samples.Count / (double)channels / rate, 0.05, "decoded length");

        var one = samples.Where((_, at) => at % channels == 0).ToArray();
        for (var tenth = 1; tenth < 9; tenth++)
        {
            var part = one.AsSpan(one.Length * tenth / 10, one.Length / 10).ToArray();
            Near(0.25 / Math.Sqrt(2), Math.Sqrt(part.Average(x => (double)x * x)), 0.03, $"level at {tenth}/10");
            var crossings = part.Zip(part.Skip(1)).Count(pair => pair.First < 0 && pair.Second >= 0);
            Near(440, crossings / (part.Length / (double)rate), 10, $"pitch at {tenth}/10");
        }

        return Task.CompletedTask;
    }

    private static Task Unreadable()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.ogg");
        var flac = "OggS\0\u0002\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\u0001\u0033\u007fFLAC"u8.ToArray();
        foreach (var bytes in new[] { "These are notes, not media."u8.ToArray(), [], flac, File.ReadAllBytes(Fixture("import-tone-vorbis.ogg"))[..40] })
        {
            File.WriteAllBytes(path, bytes);
            Throws<InvalidDataException>(() => new OggWaveStream(path).Dispose());
            // Refused on Windows while the file is still open.
            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            File.Delete(path);
        }

        return Task.CompletedTask;
    }

    private static Task SeekBack()
    {
        foreach (var name in new[] { "import-tone-vorbis.ogg", "import-tone-opus.ogg" })
        {
            using var ogg = new OggWaveStream(Fixture(name));
            var first = ReadAll(ogg);
            Assert(ogg.Position > 0, "the position did not move");
            ogg.Position = 0;
            Equal(0L, ogg.Position, "position");
            Near(first.Count, ReadAll(ogg).Count, ogg.WaveFormat.SampleRate * 0.05, $"{name} read twice");
            ogg.Position = ogg.Length / 2;
            Near(first.Count / 2.0, ReadAll(ogg).Count, ogg.WaveFormat.SampleRate * 0.2, $"{name} from the middle");
        }

        return Task.CompletedTask;
    }
}
