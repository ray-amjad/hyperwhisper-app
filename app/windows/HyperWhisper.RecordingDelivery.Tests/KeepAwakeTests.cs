using HyperWhisper.Services;
using static HyperWhisper.RecordingDelivery.Tests.TestAssert;

namespace HyperWhisper.RecordingDelivery.Tests;

internal static class KeepAwakeTests
{
    internal static void RunAll(Action<string, Action> run)
    {
        run("keep awake: one request from the first recording second to the end of the transcription", () =>
        {
            var (started, ended) = (0, 0);
            var awake = new KeepAwakeService(() => { started++; return new Request(() => ended++); });

            awake.Update(false);
            Equal(0, started, "requests while idle");
            awake.Update(true);   // recording
            awake.Update(true);   // transcribing starts before recording ends
            awake.Update(true);
            Equal((1, 0), (started, ended), "requests during the job");
            awake.Update(false);
            awake.Update(false);
            Equal((1, 1), (started, ended), "requests after the job");
            awake.Update(true);
            Equal((2, 1), (started, ended), "requests in the next job");
        });

        run("keep awake: a refused request does not break the recording, and the next change asks again", () =>
        {
            var asked = 0;
            var awake = new KeepAwakeService(() => { asked++; return null; });
            awake.Update(true);
            awake.Update(true);
            awake.Update(false);
            Equal(2, asked, "attempts");
        });
    }

    private sealed class Request(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }
}
