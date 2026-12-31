using System.Net;
using HyperWhisper.SharedCore;

static class CloudWarmUpTests
{
    public static async Task RunAsync()
    {
        var clock = new MovingClock();
        var online = true;
        var requests = new List<HttpRequestMessage>();
        using var service = new CloudTranscriptionService(new RecordingHandler((request, _) =>
        {
            requests.Add(request);
            return online ? new HttpResponseMessage(HttpStatusCode.NoContent) : throw new HttpRequestException("offline");
        }), new StaticCredentials(), () => true) { Clock = clock };

        Assert.True(await service.WarmUpAsync("https://routing.test/"));
        Assert.Equal(HttpMethod.Head, requests[0].Method);
        Assert.Equal("https://routing.test/warmup", requests[0].RequestUri!.ToString());
        Assert.True(requests[0].Headers.Authorization is null && requests[0].Content is null && !requests[0].Headers.Any());

        clock.Now += TimeSpan.FromSeconds(59);
        Assert.False(await service.WarmUpAsync("https://routing.test"));
        Assert.Equal(1, requests.Count);
        Assert.True(await service.WarmUpAsync("https://routing.test", force: true));
        clock.Now += TimeSpan.FromSeconds(60);
        Assert.True(await service.WarmUpAsync("https://routing.test"));
        Assert.Equal(3, requests.Count);

        // A failed one is quiet and does not hold back the next.
        clock.Now += TimeSpan.FromSeconds(60);
        online = false;
        Assert.False(await service.WarmUpAsync("https://routing.test"));
        online = true;
        Assert.True(await service.WarmUpAsync("https://routing.test"));
    }

    private sealed class MovingClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
