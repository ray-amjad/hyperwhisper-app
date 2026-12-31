using System.Net;
using HyperWhisper.PortableApplication;

/// <summary>Test Connection asks the entered model for an answer, and reads what comes back.</summary>
static class CustomEndpointTestTests
{
    private const string Url = "http://localhost:1234/v1/chat/completions";

    public static async Task RunAsync()
    {
        const string hello = """{"choices":[{"message":{"role":"assistant","content":" Hello! "}}]}""";
        string? body = null;
        var server = new LocalModelListTests.Server(request =>
        {
            body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage { Content = new StringContent(hello) };
        });
        using (var client = new HttpClient(server))
        {
            var passed = await CustomEndpointTest.RunAsync(client, Url, "my-model", " key ", default);
            Check(passed is { Success: true, Detail: "Hello!" }, $"a good answer reads {passed}");
            Check(server.Last is { Method.Method: "POST" } && server.Last.RequestUri!.AbsoluteUri == Url
                && server.Last.Headers.Authorization?.Parameter == "key" && body!.Contains("\"my-model\"", StringComparison.Ordinal),
                "the test does not use the entered model and key");
            await CustomEndpointTest.RunAsync(client, Url, "my-model", null, default);
            Check(server.Last.Headers.Authorization is null, "a blank key was sent");
            Check((await CustomEndpointTest.RunAsync(client, "ftp://host", "m", null, default)).Outcome == EndpointTestOutcome.Invalid, "an FTP address was tested");
        }

        foreach (var (status, answer, expected) in new[]
        {
            (HttpStatusCode.NotFound, """{"error":{"message":"model 'x' not found"}}""", new EndpointTestResult(EndpointTestOutcome.Refused, "model 'x' not found", 404)),
            (HttpStatusCode.Unauthorized, """{"error":"bad key"}""", new(EndpointTestOutcome.Refused, "bad key", 401)),
            (HttpStatusCode.BadGateway, "<html>", new(EndpointTestOutcome.Refused, "", 502)),
            (HttpStatusCode.OK, "", new(EndpointTestOutcome.WrongFormat, "")),
            (HttpStatusCode.OK, """{"data":[]}""", new(EndpointTestOutcome.WrongFormat, "")),
            (HttpStatusCode.OK, """{"choices":[]}""", new(EndpointTestOutcome.WrongFormat, "")),
            (HttpStatusCode.OK, """{"choices":[{"message":{"content":null}}]}""", new(EndpointTestOutcome.WrongFormat, "")),
        })
        {
            using var client = new HttpClient(new LocalModelListTests.Server(_ => new HttpResponseMessage(status) { Content = new StringContent(answer) }));
            var result = await CustomEndpointTest.RunAsync(client, Url, "x", null, default);
            Check(result == expected && !result.Success, $"'{answer}' reads {result}");
        }

        using (var off = new HttpClient(new LocalModelListTests.Server(_ => throw new HttpRequestException("refused"))))
            Check(await CustomEndpointTest.RunAsync(off, Url, "x", null, default) is { Outcome: EndpointTestOutcome.Unreachable, Detail: "refused" }, "a server that is off is not reported");
        using (var slow = new HttpClient(new Slow()))
            Check((await CustomEndpointTest.RunAsync(slow, Url, "x", null, default, TimeSpan.FromMilliseconds(50))).Outcome == EndpointTestOutcome.TimedOut, "a slow server has no time limit");
        Console.WriteLine("Custom endpoint test tests passed.");
    }

    private sealed class Slow : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Custom endpoint test: " + message);
    }
}
