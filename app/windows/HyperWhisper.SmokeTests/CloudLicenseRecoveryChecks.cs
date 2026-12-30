// CLOUD LICENCE RECOVERY (macOS parity, app PR #51)
//
// A valid account key can be refused by a stale verdict on the Cloud service. The
// app must then confirm the key, refresh that verdict and send the audio once
// more, and keep the first refusal in every other case. The rule runs here with
// scripted steps, then through both real send paths and the real /usage request
// over a stub HttpClient. macOS counterpart:
// hyperwhisperTests/HyperWhisperCloudLicenseRecoveryTests.swift.

using System.IO;
using System.Net;
using System.Net.Http;
using HyperWhisper.Models;
using HyperWhisper.Services;

namespace HyperWhisper.SmokeTests;

internal static class CloudLicenseRecoveryChecks
{
    private const string StaleKey = "stale-key";
    private const string FreshKey = "fresh-key";
    private static readonly Guid RecordingId = Guid.NewGuid();

    public static void RunAll(Action<string, Action> run)
    {
        run("cloud licence recovery: a refused valid licence is confirmed, refreshed and sent once more with the current key", () =>
        {
            var rig = new Rig();
            var result = Await(rig.Send(_ => rig.Sent.Count == 1 ? throw Refusal() : "ok"));
            Assert(result == "ok", $"got '{result}'");
            Expect(rig, sent: [StaleKey, FreshKey], probed: [StaleKey], refreshed: [FreshKey]);
        });

        run("cloud licence recovery: an accepted upload checks nothing", () =>
        {
            var rig = new Rig();
            Await(rig.Send(_ => "ok"));
            Expect(rig, sent: [StaleKey], probed: [], refreshed: []);
        });

        run("cloud licence recovery: an unconfirmed licence keeps the first refusal and sends nothing more", () =>
        {
            var rig = new Rig { Confirmed = false };
            ExpectFirstRefusal(rig);
            Expect(rig, sent: [StaleKey], probed: [StaleKey], refreshed: []);
        });

        run("cloud licence recovery: a licence removed meanwhile is never sent as a guest", () =>
        {
            var rig = new Rig { Identity = ("device-id", false) };
            ExpectFirstRefusal(rig);
            Expect(rig, sent: [StaleKey], probed: [StaleKey], refreshed: []);
        });

        run("cloud licence recovery: a failed server refresh keeps the first refusal", () =>
        {
            var rig = new Rig { Refreshed = false };
            ExpectFirstRefusal(rig);
            Expect(rig, sent: [StaleKey], probed: [StaleKey], refreshed: [FreshKey]);
        });

        run("cloud licence recovery: a step that throws keeps the first refusal", () =>
        {
            var rig = new Rig { OnProbe = () => throw new InvalidOperationException("probe") };
            ExpectFirstRefusal(rig);
            Expect(rig, sent: [StaleKey], probed: [StaleKey], refreshed: []);

            rig = new Rig { OnRefresh = () => throw new HttpRequestException("refresh") };
            ExpectFirstRefusal(rig);
            Expect(rig, sent: [StaleKey], probed: [StaleKey], refreshed: [FreshKey]);
        });

        run("cloud licence recovery: a second refusal stops there", () =>
        {
            var rig = new Rig();
            var error = Throws<TranscriptionException>(rig.Send(_ => throw Refusal()));
            Assert(error.Code == TranscriptionErrorCode.Unauthorized, $"got {error.Code}");
            Expect(rig, sent: [StaleKey, FreshKey], probed: [StaleKey], refreshed: [FreshKey]);
        });

        run("cloud licence recovery: an error that is not a refusal is not repaired", () =>
        {
            var rig = new Rig();
            var error = Throws<TranscriptionException>(rig.Send(_ =>
                throw new TranscriptionException(TranscriptionErrorCode.QuotaExceeded, "no credits", "Test", 402)));
            Assert(error.Code == TranscriptionErrorCode.QuotaExceeded, $"got {error.Code}");
            Expect(rig, sent: [StaleKey], probed: [], refreshed: []);
        });

        run("cloud licence recovery: a cancel during either step is a cancel, not a refusal", () =>
        {
            // Both steps answer false on a cancel, as the real probe does.
            using var duringProbe = new CancellationTokenSource();
            var rig = new Rig { Confirmed = false, OnProbe = duringProbe.Cancel };
            Throws<OperationCanceledException>(rig.Send(_ => throw Refusal(), duringProbe.Token));
            Expect(rig, sent: [StaleKey], probed: [StaleKey], refreshed: []);

            using var duringRefresh = new CancellationTokenSource();
            rig = new Rig { OnRefresh = duringRefresh.Cancel };
            Throws<OperationCanceledException>(rig.Send(_ => throw Refusal(), duringRefresh.Token));
            Expect(rig, sent: [StaleKey], probed: [StaleKey], refreshed: [FreshKey]);
        });

        run("cloud licence recovery: the server refresh forces a re-read for that key and leaves the credits panel alone", () =>
        {
            var handler = new Handler(_ => Reply(HttpStatusCode.OK, "{\"credits_remaining\":5,\"is_licensed\":true}"));
            using var manager = new HyperWhisperCloudManager(new HttpClient(handler), () => DateTime.UnixEpoch);
            Assert(Await(manager.RefreshServerLicenseCacheAsync(FreshKey, CancellationToken.None)), "a licensed reply was refused");
            var uri = handler.Uris.Single();
            Assert(uri.AbsolutePath == "/usage" && uri.Query == "?force_refresh=true", $"asked {uri}");
            Assert(handler.Keys.Single() == FreshKey, "the key is not in the Authorization header");
            Assert(manager.Credits == null && !manager.HasError && !manager.IsFetchingCredits, "the refresh wrote panel state");
        });

        run("cloud licence recovery: the server refresh is true only for a 200 that says licensed", () =>
        {
            Func<HttpResponseMessage>[] refusals =
            [
                () => Reply(HttpStatusCode.OK, "{\"is_licensed\":false}"),
                () => Reply(HttpStatusCode.OK, "{}"),
                () => Reply(HttpStatusCode.OK, "null"),
                () => Reply(HttpStatusCode.OK, "<html>sign in to the network</html>"),
                () => Reply(HttpStatusCode.Unauthorized, "{\"is_licensed\":true}"),
                () => Reply(HttpStatusCode.ServiceUnavailable, ""),
                () => throw new HttpRequestException("offline"),
                () => throw new TaskCanceledException("timed out"),
            ];
            for (var i = 0; i < refusals.Length; i++)
            {
                var reply = refusals[i];
                using var manager = new HyperWhisperCloudManager(new HttpClient(new Handler(_ => reply())), () => DateTime.UnixEpoch);
                Assert(!Await(manager.RefreshServerLicenseCacheAsync(FreshKey, CancellationToken.None)), $"reply {i} counted as licensed");
                Assert(!manager.HasError, $"reply {i} wrote an error on the credits panel");
            }

            var unsent = new Handler(_ => Reply(HttpStatusCode.OK, "{\"is_licensed\":true}"));
            using var notAKey = new HyperWhisperCloudManager(new HttpClient(unsent), () => DateTime.UnixEpoch);
            Assert(!Await(notAKey.RefreshServerLicenseCacheAsync("not\r\na key", CancellationToken.None)), "text that cannot be a key counted as licensed");
            Assert(unsent.Uris.Count == 0, "text that cannot be a key was sent");

            using var cts = new CancellationTokenSource();
            using var cancelled = new HyperWhisperCloudManager(
                new HttpClient(new Handler(_ => { cts.Cancel(); throw new TaskCanceledException(); })), () => DateTime.UnixEpoch);
            Throws<OperationCanceledException>(cancelled.RefreshServerLicenseCacheAsync(FreshKey, cts.Token));
        });

        run("Cloud uploads report only the current request's credits after charged silence", () => WithAudio(audio =>
        {
            var body = """{"no_speech_detected":true,"cost":{"credits":9.1}}""";
            string? used = null;
            var handler = new Handler(_ =>
            {
                var response = Reply(HttpStatusCode.OK, body);
                if (used != null) response.Headers.Add("X-Credits-Used", used);
                return response;
            });
            using var service = new HyperWhisperCloudService(
                () => new HttpClient(handler), () => DateTime.UnixEpoch, licenseRecovery: new Rig().Recovery);
            var silence = Throws<TranscriptionException>(service.TranscribeAsync(audio));
            Assert(silence.Code == TranscriptionErrorCode.NoSpeechDetected && service.LastCreditsUsed == 9.1,
                "the silent request lost its charge");

            body = """{"text":"hello"}""";
            used = "2.0";
            Await(service.TranscribeAsync(audio));
            Assert(service.LastCreditsUsed == 2, "success kept the previous silent charge");
            used = "2.5";
            Await(service.TranscribeAsync(audio));
            Assert(service.LastCreditsUsed == 2.5, "a fractional success header was ignored");
            used = null;
            Await(service.TranscribeAsync(audio));
            Assert(service.LastCreditsUsed == null, "a missing header kept the previous charge");
            used = "2";
            Await(service.TranscribeAsync(audio));
            Assert(service.LastCreditsUsed == 2, "an integer success header was ignored");

            var missing = Throws<TranscriptionException>(service.TranscribeAsync(audio + ".missing"));
            Assert(missing.Code == TranscriptionErrorCode.AudioFileNotFound && service.LastCreditsUsed == null,
                "a request that failed before upload kept the previous charge");
        }));

        foreach (var refusal in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden })
        {
            run($"cloud licence recovery: the HyperWhisper Cloud upload survives one stale {(int)refusal}", () => WithAudio(audio =>
            {
                var rig = new Rig { StartKey = StaleKey };
                var handler = StaleVerdict(refusal);
                using var service = new HyperWhisperCloudService(() => new HttpClient(handler), () => DateTime.UnixEpoch, licenseRecovery: rig.Recovery);
                var text = Await(service.TranscribeAsync(
                    audio, "en", null, null, null, null, CancellationToken.None, recordingId: RecordingId));
                Assert(text == "hello", $"got '{text}'");
                ExpectUploads(handler);
                Assert(service.LastDiagnostics?.HttpStatusCode == 200, $"diagnostics kept {service.LastDiagnostics?.HttpStatusCode}");
            }));

            run($"cloud licence recovery: a routed upload survives one stale {(int)refusal}", () => WithAudio(audio =>
            {
                var rig = new Rig { StartKey = StaleKey };
                var handler = StaleVerdict(refusal);
                using var client = new HttpClient(handler);
                var text = Await(HyperWhisperRoutedTranscriptionClient.TranscribeAsync(
                    client, "azure-mai", "Routed test", audio, "en", null, CancellationToken.None,
                    recordingId: RecordingId, licenseRecovery: rig.Recovery));
                Assert(text == "hello", $"got '{text}'");
                ExpectUploads(handler);
            }));
        }
    }

    // One recovery with scripted steps, recording the key each step was given.
    private sealed class Rig
    {
        public bool Confirmed = true;
        public bool Refreshed = true;
        public Action? OnProbe;
        public Action? OnRefresh;
        public string? StartKey; // the identity of the first read, for the real send paths
        public (string Key, bool IsLicensed) Identity = (FreshKey, true);
        public readonly List<string> Sent = [];
        public readonly List<string> Probed = [];
        public readonly List<string> RefreshedKeys = [];

        public CloudLicenseRecovery Recovery => new(
            () =>
            {
                if (StartKey is not { } start) return Identity;
                StartKey = null;
                return (start, true);
            },
            (key, _) => { Probed.Add(key); OnProbe?.Invoke(); return Task.FromResult(Confirmed); },
            (key, _) => { RefreshedKeys.Add(key); OnRefresh?.Invoke(); return Task.FromResult(Refreshed); });

        public Task<string> Send(Func<string, string> reply, CancellationToken token = default) =>
            Recovery.SendAsync(StaleKey, key => { Sent.Add(key); return Task.FromResult(reply(key)); }, token);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public readonly List<Uri> Uris = [];
        public readonly List<string?> Keys = [];
        public readonly List<string?> RecordingIds = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uris.Add(request.RequestUri!);
            Keys.Add(KeyOf(request));
            RecordingIds.Add(request.Headers.TryGetValues("X-HyperWhisper-Recording-Id", out var ids) ? ids.Single() : null);
            return Task.FromResult(respond(request));
        }
    }

    // Refuses the stale key and accepts the fresh one.
    private static Handler StaleVerdict(HttpStatusCode refusal) => new(request =>
        KeyOf(request) == FreshKey
            ? Reply(HttpStatusCode.OK, "{\"text\":\"hello\"}")
            : Reply(refusal, "{\"error\":\"Invalid license key\"}"));

    private static string? KeyOf(HttpRequestMessage request) =>
        request.Headers.Authorization is { Scheme: "Bearer" } header ? header.Parameter : null;

    private static void ExpectUploads(Handler handler)
    {
        Assert(handler.Keys.SequenceEqual([StaleKey, FreshKey]), $"uploaded {handler.Keys.Count} time(s): {string.Join(", ", handler.Keys)}");
        Assert(handler.Uris.All(uri => uri.AbsolutePath == "/transcribe"), "an upload went to another path");
        Assert(handler.Uris[0] == handler.Uris[1], "more than the key changed between the uploads");
        Assert(!handler.Uris[0].Query.Contains(StaleKey) && !handler.Uris[1].Query.Contains(FreshKey), "a key is in the URL");
        Assert(handler.RecordingIds.All(id => id == RecordingId.ToString("D")), "an upload lost the recording ID");
    }

    private static void ExpectFirstRefusal(Rig rig)
    {
        var refusal = Refusal();
        var error = Throws<TranscriptionException>(rig.Send(_ => throw refusal));
        Assert(ReferenceEquals(error, refusal), $"the first refusal was replaced by {error.Code}");
    }

    private static void Expect(Rig rig, string[] sent, string[] probed, string[] refreshed)
    {
        Assert(rig.Sent.SequenceEqual(sent), $"sent with [{string.Join(", ", rig.Sent)}]");
        Assert(rig.Probed.SequenceEqual(probed), $"probed [{string.Join(", ", rig.Probed)}]");
        Assert(rig.RefreshedKeys.SequenceEqual(refreshed), $"refreshed [{string.Join(", ", rig.RefreshedKeys)}]");
    }

    private static TranscriptionException Refusal() =>
        new(TranscriptionErrorCode.Unauthorized, "refused", "Test", 401);

    private static HttpResponseMessage Reply(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private static void WithAudio(Action<string> check)
    {
        var path = Path.Combine(Path.GetTempPath(), $"hw-licence-recovery-{Guid.NewGuid():N}.wav");
        File.WriteAllBytes(path, new byte[1024]);
        try { check(path); }
        finally { File.Delete(path); }
    }

    private static T Await<T>(Task<T> task) => task.GetAwaiter().GetResult();

    private static TException Throws<TException>(Task task) where TException : Exception
    {
        try { task.GetAwaiter().GetResult(); }
        catch (TException ex) { return ex; }
        throw new InvalidOperationException($"expected {typeof(TException).Name}, nothing was thrown");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
