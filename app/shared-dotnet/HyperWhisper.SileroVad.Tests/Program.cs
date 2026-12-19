using System.Buffers.Binary;
using HyperWhisper.PortableApplication.Audio;
using HyperWhisper.SileroVad;

// The Silero detector Windows "Remove silence before transcription" runs (and Linux's batch trim),
// on the packaged model, through the managed ONNX Runtime binding HyperWhisper.SileroVad pins and
// the native runtime version Windows x64 loads from parakeet-engine (1.20.1).

var root = Path.Combine(Path.GetTempPath(), $"hw-silero-tests-{Guid.NewGuid():N}");
Directory.CreateDirectory(root);
var model = Path.Combine(AppContext.BaseDirectory, "silero_vad.onnx");
var failures = 0;

async Task Run(string name, Func<Task> test)
{
    try { await test(); Console.WriteLine($"PASS {name}"); }
    catch (Exception exception) { failures++; Console.WriteLine($"FAIL {name}: {exception.Message}"); }
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

// The onboarding clip: 5.7 s of one person speaking, 16 kHz mono 16-bit, NAudio's 46-byte header.
static short[] LoadSpeech()
{
    var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "onboarding-sample.wav"));
    var offset = 12;
    while (offset + 8 <= bytes.Length && !bytes.AsSpan(offset, 4).SequenceEqual("data"u8))
        offset += 8 + BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 4)) ;
    var length = Math.Min(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 4)), bytes.Length - offset - 8);
    var samples = new short[length / 2];
    for (var index = 0; index < samples.Length; index++)
        samples[index] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(offset + 8 + index * 2));
    return samples;
}

// 12 s of silence, the clip at `gain`, 15 s of silence: a 33 s canonical WAV.
static string WriteRecording(string path, short[] speech, double gain)
{
    var samples = new short[16000 * 12 + speech.Length + 16000 * 15];
    for (var index = 0; index < speech.Length; index++)
        samples[16000 * 12 + index] = (short)Math.Round(speech[index] * gain);
    using var stream = File.Create(path);
    CanonicalPcmWave.WriteHeader(stream, new WavePcmInfo(16000, 1, 16, samples.Length * 2L), samples.Length * 2L);
    stream.Position = CanonicalPcmWave.HeaderSize;
    var buffer = new byte[samples.Length * 2];
    for (var index = 0; index < samples.Length; index++)
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(index * 2), samples[index]);
    stream.Write(buffer);
    return path;
}

try
{
    var speech = LoadSpeech();
    var speechSeconds = speech.Length / 16000.0;
    Assert(speechSeconds is > 5 and < 6, $"unexpected onboarding clip length {speechSeconds:F2}s");

    await Run("packaged model loads and runs on the pinned ONNX Runtime", async () =>
    {
        using var session = new OnnxSileroInferenceSession(model);
        var silence = session.Run(new float[512], new float[256]);
        Assert(silence.IsSuccess && silence.Value!.State.Length == 256 && silence.Value.SpeechProbability is >= 0 and < 0.5f,
            $"silence did not run as non-speech: {silence.Error?.Code} {silence.Value?.SpeechProbability}");
        await Task.CompletedTask;
    });

    await Run("speech in silence is trimmed to the speech", async () =>
    {
        var recording = WriteRecording(Path.Combine(root, "normal.wav"), speech, 1.0);
        using var detector = new SileroVoiceActivityDetector(new OnnxSileroInferenceSession(model));
        var outcome = await SilenceTrimBeforeTranscription.Create(detector)
            .RunAsync(recording, 33, enabled: true, Path.Combine(root, "scratch"));
        Assert(outcome.WasTrimmed, $"not trimmed ({outcome.Reason})");
        Assert(outcome.TranscriptionDurationSeconds > speechSeconds * 0.6 && outcome.TranscriptionDurationSeconds < speechSeconds + 1,
            $"trimmed to {outcome.TranscriptionDurationSeconds:F2}s for {speechSeconds:F2}s of clip");
        SilenceTrimBeforeTranscription.DeleteTrimmedCopy(outcome);
    });

    // The review's case: a quiet speaker. At -30 dB the clip falls under the energy detector's RMS
    // threshold, which would cut it; Silero keeps it.
    await Run("quiet speech is kept by Silero where the energy detector loses it", async () =>
    {
        const double gain = 0.0316; // -30 dB
        var recording = WriteRecording(Path.Combine(root, "quiet.wav"), speech, gain);
        using var detector = new SileroVoiceActivityDetector(new OnnxSileroInferenceSession(model));
        var silero = await SilenceTrimBeforeTranscription.Create(detector)
            .RunAsync(recording, 33, enabled: true, Path.Combine(root, "scratch"));
        Assert(silero.WasTrimmed && silero.TranscriptionDurationSeconds > speechSeconds * 0.6,
            $"Silero cut quiet speech ({silero.Reason}, {silero.TranscriptionDurationSeconds:F2}s of {speechSeconds:F2}s)");
        SilenceTrimBeforeTranscription.DeleteTrimmedCopy(silero);

        var energy = await SilenceTrimBeforeTranscription.Create(new PcmEnergyVoiceActivityDetector())
            .RunAsync(recording, 33, enabled: true, Path.Combine(root, "scratch"));
        Assert(!energy.WasTrimmed || energy.TranscriptionDurationSeconds < speechSeconds * 0.6,
            $"the fixture is not quiet enough to show the energy detector's failure ({energy.TranscriptionDurationSeconds:F2}s kept)");
        SilenceTrimBeforeTranscription.DeleteTrimmedCopy(energy);
    });

    await Run("a missing model fails to load (the caller then transcribes the original)", async () =>
    {
        var threw = false;
        try { using var _ = new OnnxSileroInferenceSession(Path.Combine(root, "missing.onnx")); }
        catch (FileNotFoundException) { threw = true; }
        Assert(threw, "a missing model did not throw FileNotFoundException");
        await Task.CompletedTask;
    });
}
finally
{
    try { Directory.Delete(root, recursive: true); } catch (IOException) { }
}

if (failures > 0)
{
    Console.WriteLine($"{failures} Silero VAD test(s) failed.");
    return 1;
}
Console.WriteLine("HyperWhisper.SileroVad tests passed.");
return 0;
