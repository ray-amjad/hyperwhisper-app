using HyperWhisper.Data.Entities;
using HyperWhisper.Services.FileJobs;
using static HyperWhisper.HistoryFiles.Tests.TestAssert;

namespace HyperWhisper.HistoryFiles.Tests;

/// <summary>Which dictation can run while a file is transcribed.</summary>
internal static class DictationBesideFileTests
{
    private static readonly Mode Cloud = new() { ProviderType = "cloud", CloudProvider = "openai" };

    private static Mode Whisper(string model) => new() { ProviderType = "local", LocalEngine = "whisper", ModelType = model };

    private static Mode Parakeet(string model, string language = "auto") =>
        new() { ProviderType = "local", LocalEngine = "parakeet", LocalParakeetModel = model, Language = language };

    public static (string, Func<Task>)[] All =>
    [
        ("beside a file: any dictation runs beside a cloud file, and a cloud dictation beside any file", () =>
        {
            foreach (var other in new[] { Cloud, Whisper("base"), Parakeet("v3") })
            {
                Assert(DictationBesideFile.CanRun(Cloud, other), $"{other.LocalEngine} refused beside a cloud file");
                Assert(DictationBesideFile.CanRun(other, Cloud), $"cloud refused beside a {other.LocalEngine} file");
            }

            return Task.CompletedTask;
        }),
        ("beside a file: one on-device model serves both, another one would end the file", () =>
        {
            Assert(DictationBesideFile.CanRun(Whisper("base"), Whisper("base")), "the same Whisper model was refused");
            Assert(DictationBesideFile.CanRun(Parakeet("v3"), Parakeet("v3")), "the same Parakeet model was refused");
            Assert(!DictationBesideFile.CanRun(Whisper("base"), Whisper("small")), "another Whisper model was let in");
            Assert(!DictationBesideFile.CanRun(Parakeet("v3"), Parakeet("v2")), "another Parakeet model was let in");
            Assert(!DictationBesideFile.CanRun(Parakeet("v3", "en"), Parakeet("v3", "de")), "another daemon language was let in");
            Assert(!DictationBesideFile.CanRun(Parakeet("v3"), Whisper("base")), "Whisper was let in beside Parakeet");
            Assert(!DictationBesideFile.CanRun(Whisper("base"), Parakeet("v3")), "Parakeet was let in beside Whisper");
            return Task.CompletedTask;
        }),
    ];
}
