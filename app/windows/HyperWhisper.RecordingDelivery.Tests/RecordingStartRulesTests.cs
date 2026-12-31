using HyperWhisper.Services;
using static HyperWhisper.RecordingDelivery.Tests.TestAssert;

namespace HyperWhisper.RecordingDelivery.Tests;

internal static class RecordingStartRulesTests
{
    internal static void RunAll(Action<string, Action> run)
    {
        run("recording start: a cloud mode needs a network and a key, a local mode needs neither", () =>
        {
            Equal(CloudStartBlock.None, RecordingStartRules.BlockFor(cloudMode: false, online: false, credentialPresent: false), "local mode");
            Equal(CloudStartBlock.None, RecordingStartRules.BlockFor(cloudMode: true, online: true, credentialPresent: true), "ready cloud mode");
            Equal(CloudStartBlock.Offline, RecordingStartRules.BlockFor(cloudMode: true, online: false, credentialPresent: true), "offline");
            Equal(CloudStartBlock.Offline, RecordingStartRules.BlockFor(cloudMode: true, online: false, credentialPresent: false), "offline without a key");
            Equal(CloudStartBlock.MissingCredential, RecordingStartRules.BlockFor(cloudMode: true, online: true, credentialPresent: false), "no key");
        });

        run("recording start: a microphone that comes back within 3.2 seconds is used", () =>
        {
            var waited = TimeSpan.Zero;
            Task Delay(TimeSpan t) { waited += t; return Task.CompletedTask; }

            var looks = 0;
            That(RecordingStartRules.WaitForMicrophoneAsync(() => ++looks == 3, () => false, Delay).Result, "the microphone was not found");
            Equal(3, looks, "looks");
            Equal(TimeSpan.FromMilliseconds(800), waited, "waited until found");

            (looks, waited) = (0, TimeSpan.Zero);
            That(!RecordingStartRules.WaitForMicrophoneAsync(() => { looks++; return false; }, () => false, Delay).Result, "a missing microphone was found");
            Equal(6, looks, "looks before giving up");
            Equal(TimeSpan.FromMilliseconds(3200), waited, "the longest wait");
        });

        run("recording start: letting go of the key ends the wait for a microphone", () =>
        {
            var (looks, asked) = (0, 0);
            That(!RecordingStartRules.WaitForMicrophoneAsync(() => { looks++; return false; }, () => ++asked > 1, _ => Task.CompletedTask).Result,
                "an abandoned start went on");
            Equal(1, looks, "looks after the user gave up");
        });
    }
}
