// A USER'S OWN MP3 OR M4A KEEPS ITS TYPE IN THE RECORDINGS FOLDER (issue #3268)
//
// A cloud mode uploads the user's file as it is, and History keeps a copy. The copy
// was always named .wav, so playback opened MP3 bytes as a WAV and the upload was
// labelled audio/wav. The files here are real: Windows encodes them.

using System.IO;
using HyperWhisper.Services;
using HyperWhisper.Services.Transcription;
using NAudio.MediaFoundation;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace HyperWhisper.SmokeTests;

internal static class ImportedAudioTypeChecks
{
    public static void RunAll(Action<string, Action> run)
    {
        run("history: an imported MP3 or M4A keeps its type, opens in History and uploads under its own MIME type (#3268)", () =>
        {
            var folder = Path.Combine(Path.GetTempPath(), "HyperWhisper.SmokeTests", $"import-3268-{Guid.NewGuid():N}");
            Directory.CreateDirectory(folder);
            var saved = new List<string>();
            try
            {
                var tone = new SignalGenerator(44100, 1) { Gain = 0.1, Frequency = 440 }.Take(TimeSpan.FromSeconds(1));
                var wav = Path.Combine(folder, "tone.wav");
                WaveFileWriter.CreateWaveFile16(wav, tone);
                var mp3 = Path.Combine(folder, "TONE.MP3");
                var m4a = Path.Combine(folder, "tone.m4a");
                MediaFoundationApi.Startup();
                using (var reader = new WaveFileReader(wav)) MediaFoundationEncoder.EncodeToMp3(reader, mp3);
                using (var reader = new WaveFileReader(wav)) MediaFoundationEncoder.EncodeToAac(reader, m4a);

                foreach (var (source, extension, mime) in new[]
                {
                    (wav, ".wav", "audio/wav"), (mp3, ".mp3", "audio/mpeg"), (m4a, ".m4a", "audio/mp4"),
                })
                {
                    var path = HistoryService.Instance.SaveAudioFile(source, ownsSource: false);
                    saved.Add(path);
                    Assert(File.Exists(source) && File.ReadAllBytes(path).AsSpan().SequenceEqual(File.ReadAllBytes(source)),
                        $"{extension}: the saved copy is not the user's file");

                    // The step History's playback failed on. Not AudioPlaybackService.Load: it also
                    // opens a sound output, and the CI machine has none.
                    using (var decoded = AudioFileDecoder.Open(path))
                    {
                        Assert(decoded.Samples.Read(new float[4410], 0, 4410) > 0, $"{extension}: History cannot read {Path.GetExtension(path)}");
                    }
                    Assert(Path.GetExtension(path) == extension, $"{extension}: saved as {Path.GetExtension(path)}");
                    var type = TranscriptionPreflight.MimeTypeFor(path, "audio/wav");
                    Assert(type == mime, $"{extension}: uploads as {type}, not {mime}");
                    Assert(HistoryService.IsDeletableAudioPath(path), $"{extension}: History could not delete the copy");
                }

                // Any other name keeps the old .wav: only the types the app plays are kept.
                var odd = Path.Combine(folder, "tone.tmp");
                File.Copy(wav, odd);
                saved.Add(HistoryService.Instance.SaveAudioFile(odd, ownsSource: false));
                Assert(Path.GetExtension(saved[^1]) == ".wav", $"an unknown type was saved as {Path.GetExtension(saved[^1])}");
            }
            finally
            {
                foreach (var path in saved)
                {
                    try { File.Delete(path); } catch { /* best effort */ }
                }
                try { Directory.Delete(folder, recursive: true); } catch { /* best effort */ }
            }
        });
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
