using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OllamaIntegration.Api;
using Microsoft.Extensions.Options;
using OllamaIntegration.Infrastructure;

namespace OllamaIntegration.IntegrationTests;

public sealed class ApiTests
{
    [Fact]
    public async Task CompletePipelineSupportsDiscoveryGenerationChatAndVision()
    {
        await using var app = new ApiFactory();
        using var client = app.CreateClient();
        var swagger = await client.GetAsync("/swagger/v1/swagger.json");
        Assert.Equal(HttpStatusCode.OK, swagger.StatusCode);
        var health = await client.GetFromJsonAsync<JsonElement>("/api/ollama/health");
        Assert.True(health.GetProperty("available").GetBoolean());
        Assert.Equal("0.1", health.GetProperty("version").GetString());
        Assert.Equal("sample:latest", (await client.GetFromJsonAsync<JsonElement>("/api/ollama/models"))[0].GetProperty("name").GetString());
        Assert.Equal("vision", (await client.GetFromJsonAsync<JsonElement>("/api/ollama/models/sample"))!.GetProperty("capabilities")[0].GetString());
        var generated = await client.PostAsJsonAsync("/api/ollama/generate", new { prompt = "hello" });
        Assert.Equal("hello back", (await generated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("response").GetString());
        var chat = await client.PostAsJsonAsync("/api/ollama/chat", new { messages = new[] { new { role = "user", content = "hello" } } });
        Assert.Equal("chat back", (await chat.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetProperty("content").GetString());
        var image = Convert.ToBase64String(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var vision = await client.PostAsJsonAsync("/api/ollama/vision", new { prompt = "describe", imageBase64 = image });
        Assert.Equal(HttpStatusCode.OK, vision.StatusCode);
        var jpeg = Convert.ToBase64String(new byte[] { 255, 216, 255, 217 });
        var jpegVision = await client.PostAsJsonAsync("/api/ollama/vision", new { prompt = "describe", imageBase64 = jpeg });
        Assert.Equal(HttpStatusCode.OK, jpegVision.StatusCode);
        var streaming = await client.PostAsJsonAsync("/api/ollama/generate", new { prompt = "hello", stream = true });
        Assert.Equal("application/x-ndjson", streaming.Content.Headers.ContentType!.MediaType);
        Assert.Contains("\"done\":true", await streaming.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ErrorsAreCorrelatedWithExactlyOneFileAndDoNotLeakDetails()
    {
        await using var app = new ApiFactory();
        using var client = app.CreateClient();
        var response = await client.PostAsJsonAsync("/api/ollama/generate", new { prompt = "secret", model = "missing" });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        var id = error.GetProperty("errorId").GetString();
        var file = Assert.Single(Directory.GetFiles(app.ErrorDirectory, "*.txt", SearchOption.AllDirectories));
        Assert.Contains(id!, Path.GetFileName(file));
        Assert.DoesNotContain("secret", await File.ReadAllTextAsync(file));
        Assert.DoesNotContain("stack", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InvalidJsonProducesStructuredErrorAndLog()
    {
        await using var app = new ApiFactory();
        using var client = app.CreateClient();
        var response = await client.PostAsync("/api/ollama/generate", new StringContent("{", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("errorId", out _));
        Assert.Single(Directory.GetFiles(app.ErrorDirectory, "*.txt", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task UnsupportedContentTypeExplainsHowToFixRequest()
    {
        await using var app = new ApiFactory();
        using var client = app.CreateClient();
        var response = await client.PostAsync("/api/ollama/generate", new StringContent("hello", Encoding.UTF8, "text/plain"));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Contains("application/json", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString());
    }

    [Theory]
    [InlineData(413, "too large")]
    [InlineData(415, "application/json")]
    public async Task PayloadErrorsHaveSafeStatusSpecificMessages(int status, string expected)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var middleware = new ErrorMiddleware(_ => throw new BadHttpRequestException("private details", status));
        await middleware.InvokeAsync(context, new TestErrorLogger());
        context.Response.Body.Position = 0;
        var error = await JsonSerializer.DeserializeAsync<JsonElement>(context.Response.Body);
        Assert.Equal(status, context.Response.StatusCode);
        Assert.Contains(expected, error.GetProperty("message").GetString());
        Assert.DoesNotContain("private details", error.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("unavailable", HttpStatusCode.ServiceUnavailable, "ollama_unavailable")]
    [InlineData("malformed", HttpStatusCode.BadGateway, "invalid_ollama_response")]
    [InlineData("server-error", HttpStatusCode.BadGateway, "ollama_http_error")]
    public async Task UpstreamFailuresAreLoggedAndMapped(string mode, HttpStatusCode status, string code)
    {
        await using var app = new ApiFactory(mode);
        using var client = app.CreateClient();
        var response = await client.GetAsync("/api/ollama/health");
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Single(Directory.GetFiles(app.ErrorDirectory, "*.txt", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task UnsupportedVisionIsRejected()
    {
        await using var app = new ApiFactory("no-vision");
        using var client = app.CreateClient();
        var image = Convert.ToBase64String(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var response = await client.PostAsJsonAsync("/api/ollama/vision", new { prompt = "describe", imageBase64 = image });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("unsupported_capability", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task CorsAllowsConfiguredOriginAndAnswersPreflight()
    {
        await using var app = new ApiFactory();
        using var client = app.CreateClient();
        Assert.Contains(ApiFactory.FrontendOrigin, app.Services.GetRequiredService<IOptions<CorsOptions>>().Value.GetPolicy("Frontend")!.Origins);
        using var request = new HttpRequestMessage(HttpMethod.Options, "/api/ollama/health");
        request.Headers.Add("Origin", ApiFactory.FrontendOrigin);
        request.Headers.Add("Access-Control-Request-Method", "GET");
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var origins), response.Headers.ToString());
        Assert.Equal(ApiFactory.FrontendOrigin, Assert.Single(origins!));
        Assert.True(response.Headers.TryGetValues("Access-Control-Allow-Methods", out var methods), response.Headers.ToString());
        Assert.Contains("GET", string.Join(",", methods!));
    }

    [Fact]
    public async Task CorsDoesNotAllowUnconfiguredOrigins()
    {
        await using var app = new ApiFactory();
        using var client = app.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/ollama/health");
        request.Headers.Add("Origin", "https://untrusted.example");
        var response = await client.SendAsync(request);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task InterruptedStreamReturnsTerminalErrorAndLogsOnce()
    {
        await using var app = new ApiFactory("interrupted");
        using var client = app.CreateClient();
        var response = await client.PostAsJsonAsync("/api/ollama/generate", new { prompt = "hello", stream = true });
        var lines = (await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Equal("stream_interrupted", JsonDocument.Parse(lines[1]).RootElement.GetProperty("code").GetString());
        Assert.Single(Directory.GetFiles(app.ErrorDirectory, "*.txt", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task StreamingChatReturnsMultipleChunks()
    {
        await using var app = new ApiFactory();
        using var client = app.CreateClient();
        var response = await client.PostAsJsonAsync("/api/ollama/chat", new { messages = new[] { new { role = "user", content = "hello" } }, stream = true });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/x-ndjson", response.Content.Headers.ContentType!.MediaType);
        var lines = (await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        var first = JsonSerializer.Deserialize<JsonElement>(lines[0]);
        var last = JsonSerializer.Deserialize<JsonElement>(lines[1]);
        Assert.Equal("chat", first.GetProperty("message").GetProperty("content").GetString());
        Assert.False(first.GetProperty("done").GetBoolean());
        Assert.Equal(" back", last.GetProperty("message").GetProperty("content").GetString());
        Assert.True(last.GetProperty("done").GetBoolean());
        Assert.False(Directory.Exists(app.ErrorDirectory));
    }

    [Theory]
    [InlineData("chat-interrupted", "stream_interrupted")]
    [InlineData("chat-malformed", "invalid_ollama_response")]
    [InlineData("chat-invalid", "invalid_ollama_response")]
    public async Task StreamingChatErrorsAreTerminalAndLoggedOnce(string mode, string code)
    {
        await using var app = new ApiFactory(mode);
        using var client = app.CreateClient();
        var response = await client.PostAsJsonAsync("/api/ollama/chat", new { messages = new[] { new { role = "user", content = "hello" } }, stream = true });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/x-ndjson", response.Content.Headers.ContentType!.MediaType);
        var lines = (await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Equal("chat", JsonSerializer.Deserialize<JsonElement>(lines[0]).GetProperty("message").GetProperty("content").GetString());
        var error = JsonSerializer.Deserialize<JsonElement>(lines[1]);
        Assert.Equal(code, error.GetProperty("code").GetString());
        var file = Assert.Single(Directory.GetFiles(app.ErrorDirectory, "*.txt", SearchOption.AllDirectories));
        Assert.Contains(error.GetProperty("errorId").GetString()!, Path.GetFileName(file));
    }

    private sealed class ApiFactory(string mode = "normal") : WebApplicationFactory<Program>
    {
        public const string FrontendOrigin = "https://frontend.example";
        public string ErrorDirectory { get; } = Path.Combine(Path.GetTempPath(), "ollama-api-" + Guid.NewGuid().ToString("N"));
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Ollama:ErrorDirectory"] = ErrorDirectory,
                ["Cors:AllowedOrigins:0"] = FrontendOrigin
            }));
            builder.ConfigureServices(services =>
            {
                services.Configure<CorsOptions>(options => options.AddPolicy("Frontend", policy =>
                    policy.WithOrigins(FrontendOrigin).AllowAnyHeader().AllowAnyMethod()));
                services.AddHttpClient<OllamaClient>().ConfigurePrimaryHttpMessageHandler(() => new MockHandler(mode));
            });
        }
        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            if (Directory.Exists(ErrorDirectory)) Directory.Delete(ErrorDirectory, true);
        }
    }

    private sealed class TestErrorLogger : IExceptionFileLogger
    {
        public Task<string> LogAsync(Exception exception, ErrorContext context, CancellationToken cancellationToken = default) => Task.FromResult("test-id");
    }

    private sealed class MockHandler(string mode) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            if (mode == "unavailable") throw new HttpRequestException("private diagnostic");
            if (mode == "malformed") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{") };
            if (mode == "server-error") return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            var result = path switch
            {
                "/api/tags" => "{\"models\":[{\"name\":\"sample:latest\"}]}",
                "/api/version" => "{\"version\":\"0.1\"}",
                "/api/show" when mode == "no-vision" => "{\"capabilities\":[\"completion\"]}",
                "/api/show" => "{\"capabilities\":[\"vision\"]}",
                "/api/chat" when body.Contains("\"stream\":true") => "{\"message\":{\"content\":\"chat\"},\"done\":false}\n" + (mode switch
                {
                    "chat-interrupted" => "",
                    "chat-malformed" => "{",
                    "chat-invalid" => "{\"message\":{\"content\":42},\"done\":true}\n",
                    _ => "{\"message\":{\"content\":\" back\"},\"done\":true}\n"
                }),
                "/api/chat" => "{\"message\":{\"role\":\"assistant\",\"content\":\"chat back\"},\"done\":true}",
                "/api/generate" when mode == "interrupted" => "{\"response\":\"hello\",\"done\":false}\n",
                "/api/generate" when body.Contains("\"stream\":true") => "{\"response\":\"hello\",\"done\":false}\n{\"response\":\" back\",\"done\":true}\n",
                "/api/generate" => "{\"response\":\"hello back\",\"done\":true}",
                _ => throw new InvalidOperationException("Unexpected path")
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(result) };
        }
    }
}
