using HyperWhisper.Services;
using static HyperWhisper.ModesAndModels.Tests.TestAssert;

namespace HyperWhisper.ModesAndModels.Tests;

internal static class CloudAudioFormatRecoveryTests
{
    private const string Source = "clip.m4a";

    internal static void RunAll(Action<string, Action> run)
    {
        run("415: the audio is sent once more as a WAV, and the WAV is deleted", () =>
        {
            var rig = new Rig { Answers = [new Refused(), null] };
            Equal("text", rig.Run(), "answer");
            Equal($"{Source}:-, {rig.Wav}:audio/wav", string.Join(", ", rig.Sent), "sent");
            That(!File.Exists(rig.Wav), "the WAV is still there");
        });

        run("415: a second refusal ends there", () =>
        {
            var second = new Refused();
            var rig = new Rig { Answers = [new Refused(), second] };
            Equal(second, rig.Fails<Refused>(), "error");
            Equal(2, rig.Sent.Count, "uploads");
            That(!File.Exists(rig.Wav), "the WAV is still there");
        });

        run("415: any other error is left alone, and a good answer converts nothing", () =>
        {
            var other = new InvalidOperationException("500");
            var rig = new Rig { Answers = [other] };
            Equal(other, rig.Fails<InvalidOperationException>(), "error");
            Equal(0, rig.Conversions, "conversions after another error");

            rig = new Rig { Answers = [null] };
            Equal("text", rig.Run(), "answer");
            Equal(0, rig.Conversions, "conversions after a good answer");
        });

        run("415: the refusal stands when no WAV can be made, or the file already is that WAV", () =>
        {
            foreach (var converted in new[] { null, Source })
            {
                var refusal = new Refused();
                var rig = new Rig { Answers = [refusal], Converted = _ => converted };
                Equal(refusal, rig.Fails<Refused>(), $"error for {converted ?? "no WAV"}");
                Equal(1, rig.Sent.Count, "uploads");
                Equal(0, rig.Deleted.Count, "deleted: the user's own file must stay");
            }
        });

        run("415: a WAV over the limit is not sent", () =>
        {
            var rig = new Rig { Answers = [new Refused()], MaxBytes = 3, CloudMaxBytes = 3 };
            That(rig.Fails<InvalidDataException>().Message == "4", "the size is not named");
            Equal(1, rig.Sent.Count, "uploads");
            That(!File.Exists(rig.Wav), "the WAV is still there");

            // Over Muse's own limit, but not over the Cloud's: the refusal stands.
            var refusal = new Refused();
            rig = new Rig { Answers = [refusal], MaxBytes = 3, CloudMaxBytes = 100 };
            Equal(refusal, rig.Fails<Refused>(), "error");
            That(!File.Exists(rig.Wav), "the WAV is still there");
        });

        run("415: a cancel while the WAV is made is a cancel, not a refusal", () =>
        {
            using var cancel = new CancellationTokenSource();
            var rig = new Rig { Answers = [new Refused()], Token = cancel.Token };
            rig.Converted = wav => { cancel.Cancel(); return wav; };
            rig.Fails<OperationCanceledException>();
            Equal(1, rig.Sent.Count, "uploads");
            That(!File.Exists(rig.Wav), "the WAV is still there");
        });
    }

    private sealed class Refused : Exception;

    private sealed class Rig
    {
        internal required List<Exception?> Answers { get; init; }
        internal Func<string, string?> Converted { get; set; } = wav => wav;
        internal long MaxBytes { get; init; } = 100;
        internal long CloudMaxBytes { get; init; } = 100;
        internal CancellationToken Token { get; init; }

        internal string Wav { get; } = Path.Combine(Path.GetTempPath(), $"hw-415-{Guid.NewGuid():N}.wav");
        internal List<string> Sent { get; } = [];
        internal List<string> Deleted { get; } = [];
        internal int Conversions { get; private set; }

        internal string Run() => new CloudAudioFormatRecovery
        {
            IsRefusedFormat = ex => ex is Refused,
            ToWavAsync = (_, _) =>
            {
                Conversions++;
                var made = Converted(Wav);
                if (made == Wav) File.WriteAllBytes(Wav, new byte[4]);
                return Task.FromResult(made);
            },
            Delete = path => { Deleted.Add(path); File.Delete(path); },
            MaxBytes = MaxBytes,
            TooLarge = bytes => bytes <= CloudMaxBytes ? null : new InvalidDataException(bytes.ToString()),
        }.SendAsync(Source, (path, mime) =>
        {
            Sent.Add($"{path}:{mime ?? "-"}");
            return Answers[Sent.Count - 1] is { } error ? Task.FromException<string>(error) : Task.FromResult("text");
        }, Token).GetAwaiter().GetResult();

        internal T Fails<T>() where T : Exception
        {
            try
            {
                Run();
            }
            catch (T ex)
            {
                return ex;
            }
            throw new InvalidOperationException($"no {typeof(T).Name}");
        }
    }
}
