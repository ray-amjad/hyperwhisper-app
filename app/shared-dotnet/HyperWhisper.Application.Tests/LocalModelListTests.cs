using System.Net;
using HyperWhisper.PortableApplication;

/// <summary>The model list of the endpoint window's LM Studio and Ollama tabs.</summary>
static class LocalModelListTests
{
    public static async Task RunAsync()
    {
        const string ollama = """{"models":[{"name":"llama3.2:3b","size":1},{"name":"gemma3:4b"},{"name":"llama3.2:3b"},{"size":2}]}""";
        const string lmStudio = """{"object":"list","data":[{"id":"qwen3-8b"},{"id":" "},{"id":"phi-4"}]}""";
        Check(await Fetch(ollama) is ["llama3.2:3b", "gemma3:4b"], "Ollama's models were not read");
        Check(await Fetch(lmStudio) is ["qwen3-8b", "phi-4"], "LM Studio's models were not read");
        Check(await Fetch("""{"models":[]}""") is { Count: 0 }, "a server without models is not an empty list");
        foreach (var body in new[] { "", "<html>", "[]", "{}", """{"models":3}""", "null" })
            Check(await Fetch(body) is null, $"'{body}' was read as a list");
        Check(await Fetch(ollama, HttpStatusCode.NotFound) is null, "a 404 was read as a list");
        Check(await Fetch(ollama, url: "file:///etc/passwd") is null && await Fetch(ollama, url: "localhost") is null, "a non-HTTP address was asked");

        var server = new Server(_ => throw new HttpRequestException("refused"));
        using (var client = new HttpClient(server))
            Check(await LocalModelList.FetchAsync(client, "http://localhost:1/api/tags", null, default) is null, "a server that is off was not reported");

        var asked = new Server(_ => new HttpResponseMessage { Content = new StringContent(lmStudio) });
        using (var client = new HttpClient(asked))
        {
            await LocalModelList.FetchAsync(client, "http://localhost:1234/v1/models", " key ", default);
            Check(asked.Last is { Method.Method: "GET", Headers.Authorization.Parameter: "key" }
                && asked.Last.RequestUri!.AbsoluteUri == "http://localhost:1234/v1/models", "the request is wrong");
            await LocalModelList.FetchAsync(client, "http://localhost:1234/v1/models", "", default);
            Check(asked.Last.Headers.Authorization is null, "a blank key was sent");
            using var closed = new CancellationTokenSource();
            closed.Cancel();
            var stopped = false;
            try { await LocalModelList.FetchAsync(client, "http://localhost:1234/v1/models", null, closed.Token); }
            catch (OperationCanceledException) { stopped = true; }
            Check(stopped, "closing the window did not stop the request");
        }
        Console.WriteLine("Local model list tests passed.");
    }

    private static async Task<IReadOnlyList<string>?> Fetch(
        string body, HttpStatusCode status = HttpStatusCode.OK, string url = "http://localhost:11434/api/tags")
    {
        using var client = new HttpClient(new Server(_ => new HttpResponseMessage(status) { Content = new StringContent(body) }));
        return await LocalModelList.FetchAsync(client, url, null, default);
    }

    internal sealed class Server(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public HttpRequestMessage Last { get; private set; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Last = request;
            return Task.FromResult(answer(request));
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Local model list: " + message);
    }
}
