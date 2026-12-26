using System.Net;
using Microsoft.Extensions.Options;
using OllamaIntegration.Application;
using OllamaIntegration.Infrastructure;

namespace OllamaIntegration.UnitTests;

public sealed class OllamaClientTests
{
    private static OllamaClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, int timeout = 5) =>
        new(new HttpClient(new Handler(send)) { BaseAddress = new Uri("http://localhost:11434/"), Timeout = Timeout.InfiniteTimeSpan },
            Options.Create(new OllamaOptions { RequestTimeoutSeconds = timeout }));

    [Fact]
    public async Task DiscoversModelsAndHandlesOptionalVersion()
    {
        var client = Client((r, _) => Task.FromResult(r.RequestUri!.AbsolutePath switch
        {
            "/api/tags" => Response("{\"models\":[{\"name\":\"model:latest\",\"size\":3}]}"),
            "/api/show" => Response("{\"capabilities\":[\"vision\"]}"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        }));
        Assert.Null(await client.GetVersionAsync(default));
        Assert.Equal("model:latest", Assert.Single(await client.ListAsync(default)).Name);
        Assert.Contains("vision", (await client.GetAsync("model", default))!.Capabilities!);
    }

    [Fact]
    public async Task ReadsVersionAndAllowsUnsupportedModelDetails()
    {
        var client = Client((r, _) => Task.FromResult(r.RequestUri!.AbsolutePath.EndsWith("version")
            ? Response("{\"version\":\"0.5\"}") : new HttpResponseMessage(HttpStatusCode.MethodNotAllowed)));
        Assert.Equal("0.5", await client.GetVersionAsync(default));
        Assert.Null(await client.GetAsync("model", default));
    }

    [Fact]
    public async Task FallsBackToLegacyShowNameOnBadRequest()
    {
        var calls = 0;
        var client = Client(async (request, _) =>
        {
            var body = await request.Content!.ReadAsStringAsync();
            calls++;
            if (calls == 1) return new HttpResponseMessage(HttpStatusCode.BadRequest);
            Assert.Contains("\"name\":\"m\"", body);
            return Response("{\"capabilities\":[\"vision\"]}");
        });
        Assert.Contains("vision", (await client.GetAsync("m", default))!.Capabilities!);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task SendsGenerationAndChatPayloads()
    {
        var requests = new List<string>();
        var client = Client(async (r, _) =>
        {
            requests.Add(await r.Content!.ReadAsStringAsync());
            return Response(r.RequestUri!.AbsolutePath.EndsWith("chat") ? "{\"message\":{\"content\":\"ok\"}}" : "{\"response\":\"ok\"}");
        });
        Assert.Equal("ok", (await client.GenerateAsync(new("model", "hello", false, null, null, ["YWJj"]), default)).GetProperty("response").GetString());
        Assert.Equal("ok", (await client.ChatAsync(new("model", [new("user", "hi")], false, null, null), default)).GetProperty("message").GetProperty("content").GetString());
        Assert.Contains("\"images\":[\"YWJj\"]", requests[0]);
        Assert.Contains("\"role\":\"user\"", requests[1]);
    }

    [Theory]
    [InlineData("", "invalid_ollama_response")]
    [InlineData("{", "invalid_ollama_response")]
    [InlineData("{\"models\":null}", "invalid_ollama_response")]
    public async Task RejectsInvalidResponses(string json, string code)
    {
        var client = Client((_, _) => Task.FromResult(Response(json)));
        Assert.Equal(code, (await Assert.ThrowsAsync<ApiException>(() => client.ListAsync(default))).Code);
    }

    [Fact]
    public async Task HandlesTransportErrorsTimeoutAndCancellation()
    {
        var unavailable = Client((_, _) => throw new HttpRequestException("secret"));
        Assert.Equal(503, (await Assert.ThrowsAsync<ApiException>(() => unavailable.ListAsync(default))).StatusCode);
        var failed = Client((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        Assert.Equal(502, (await Assert.ThrowsAsync<ApiException>(() => failed.ListAsync(default))).StatusCode);
        var slow = Client(async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(10), ct); return Response("{}"); }, 1);
        Assert.Equal(504, (await Assert.ThrowsAsync<ApiException>(() => slow.ListAsync(default))).StatusCode);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slow.ListAsync(cts.Token));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, 400)]
    [InlineData(HttpStatusCode.NotFound, 404)]
    [InlineData(HttpStatusCode.InternalServerError, 502)]
    public async Task MapsUpstreamFailures(HttpStatusCode upstream, int expected)
    {
        var client = Client((_, _) => Task.FromResult(new HttpResponseMessage(upstream)));
        Assert.Equal(expected, (await Assert.ThrowsAsync<ApiException>(() => client.GenerateAsync(new("m", "p", false, null, null), default))).StatusCode);
    }

    [Fact]
    public async Task StreamsUntilDone()
    {
        var client = Client((_, _) => Task.FromResult(Response("{\"response\":\"one\",\"done\":false}\n{\"response\":\"two\",\"done\":true}\n")));
        var chunks = new List<string?>();
        await foreach (var chunk in client.StreamGenerateAsync(new("m", "p", true, null, null), default))
            chunks.Add(chunk.GetProperty("response").GetString());
        Assert.Equal(new[] { "one", "two" }, chunks);
    }

    [Fact]
    public async Task DetectsInterruptedStreams()
    {
        var client = Client((_, _) => Task.FromResult(Response("{\"response\":\"one\",\"done\":false}\n")));
        var error = await Assert.ThrowsAsync<ApiException>(async () =>
        {
            await foreach (var _ in client.StreamGenerateAsync(new("m", "p", true, null, null), default)) { }
        });
        Assert.Equal("stream_interrupted", error.Code);
    }

    [Fact]
    public async Task StreamsChatChunksUntilDone()
    {
        var client = Client(async (request, _) =>
        {
            Assert.Equal("/api/chat", request.RequestUri!.AbsolutePath);
            var body = await request.Content!.ReadAsStringAsync();
            Assert.Contains("\"stream\":true", body);
            Assert.Contains("\"role\":\"user\"", body);
            return Response("{\"message\":{\"content\":\"one\"},\"done\":false}\n{\"message\":{\"content\":\"two\"},\"done\":true}\n");
        });
        var chunks = new List<string?>();
        await foreach (var chunk in client.StreamChatAsync(new("m", [new("user", "hi")], true, null, null), default))
            chunks.Add(chunk.GetProperty("message").GetProperty("content").GetString());
        Assert.Equal(new[] { "one", "two" }, chunks);
    }

    [Theory]
    [InlineData("", "stream_interrupted")]
    [InlineData("{", "invalid_ollama_response")]
    [InlineData("{\"message\":{\"content\":42},\"done\":true}", "invalid_ollama_response")]
    public async Task DetectsInterruptedAndMalformedChatStreams(string ending, string code)
    {
        var client = Client((_, _) => Task.FromResult(Response("{\"message\":{\"content\":\"one\"},\"done\":false}\n" + ending)));
        var chunks = new List<string?>();
        var error = await Assert.ThrowsAsync<ApiException>(async () =>
        {
            await foreach (var chunk in client.StreamChatAsync(new("m", [new("user", "hi")], true, null, null), default))
                chunks.Add(chunk.GetProperty("message").GetProperty("content").GetString());
        });
        Assert.Equal(new[] { "one" }, chunks);
        Assert.Equal(code, error.Code);
    }

    private static HttpResponseMessage Response(string content) => new(HttpStatusCode.OK) { Content = new StringContent(content) };
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
