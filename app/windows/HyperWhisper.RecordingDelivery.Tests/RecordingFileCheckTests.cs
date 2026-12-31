using HyperWhisper.Services;
using static HyperWhisper.RecordingDelivery.Tests.TestAssert;

namespace HyperWhisper.RecordingDelivery.Tests;

internal static class RecordingFileCheckTests
{
    public static void RunAll(Action<string, Action> run)
    {
        run("recording file: a file that is busy for a moment is waited for, four looks and no more", () =>
        {
            foreach (var (readableAt, expected, waits) in new[] { (1, true, 0), (4, true, 3), (5, false, 3) })
            {
                var (looks, waited) = (0, 0);
                var ok = RecordingFileCheck.BecomesReadableAsync("recording.wav",
                    pause => { waited++; That(pause == TimeSpan.FromMilliseconds(100), $"waited {pause}"); return Task.CompletedTask; },
                    _ => ++looks >= readableAt).GetAwaiter().GetResult();
                That(ok == expected && waited == waits, $"readable at look {readableAt}: {ok} after {waited} waits");
            }
        });

        run("recording file: only a WAV that opens and has its header is readable", () =>
        {
            var folder = Directory.CreateTempSubdirectory("recording-file-").FullName;
            try
            {
                string Write(string name, string content)
                {
                    var path = Path.Combine(folder, name);
                    File.WriteAllText(path, content);
                    return path;
                }

                That(RecordingFileCheck.IsReadable(Write("good.wav", "RIFF0000WAVEfmt ")), "a WAV was refused");
                That(!RecordingFileCheck.IsReadable(Write("zeroed.wav", new string('\0', 64))), "a zeroed file passed");
                That(!RecordingFileCheck.IsReadable(Write("cut.wav", "RIFF")), "a cut header passed");
                That(!RecordingFileCheck.IsReadable(Path.Combine(folder, "gone.wav")), "a missing file passed");
                That(!RecordingFileCheck.IsReadable(folder), "a folder passed");
            }
            finally
            {
                Directory.Delete(folder, recursive: true);
            }
        });
    }
}
