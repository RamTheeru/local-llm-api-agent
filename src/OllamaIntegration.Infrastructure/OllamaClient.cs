using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using OllamaIntegration.Application;

namespace OllamaIntegration.Infrastructure;

/// <summary>Adapter for the documented native Ollama HTTP API.</summary>
public sealed class OllamaClient(HttpClient http, IOptions<OllamaOptions> configuration) : IModelDiscovery, IModelProvider
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly TimeSpan timeout = TimeSpan.FromSeconds(configuration.Value.RequestTimeoutSeconds);

    public async Task<string?> GetVersionAsync(CancellationToken cancellationToken)
    {
        var result = await SendAsync(HttpMethod.Get, "api/version", null, true, cancellationToken);
        if (result is null) return null;
        return result.Value.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.String
            ? version.GetString() : throw InvalidResponse();
    }

    public async Task<IReadOnlyList<ModelSummary>> ListAsync(CancellationToken cancellationToken)
    {
        var result = (await SendAsync(HttpMethod.Get, "api/tags", null, false, cancellationToken))!.Value;
        if (!result.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array) throw InvalidResponse();
        var list = new List<ModelSummary>();
        foreach (var model in models.EnumerateArray())
        {
            if (model.ValueKind != JsonValueKind.Object || !model.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(name.GetString()))
                throw InvalidResponse();
            long? size = model.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var n) ? n : null;
            DateTimeOffset? modified = model.TryGetProperty("modified_at", out var m) && m.ValueKind == JsonValueKind.String && m.TryGetDateTimeOffset(out var d) ? d : null;
            JsonElement? details = model.TryGetProperty("details", out var detail) ? detail.Clone() : null;
            list.Add(new(name.GetString()!, size, modified, details));
        }
        return list;
    }

    public async Task<ModelDetails?> GetAsync(string name, CancellationToken cancellationToken)
    {
        JsonElement? result;
        try { result = await SendAsync(HttpMethod.Post, "api/show", new { model = name }, true, cancellationToken); }
        catch (ApiException ex) when (ex.StatusCode == 400 && ex.Code == "ollama_http_error")
        {
            result = await SendAsync(HttpMethod.Post, "api/show", new { name }, true, cancellationToken);
        }
        if (result is null) return null;
        IReadOnlyList<string>? capabilities = null;
        if (result.Value.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Array)
            capabilities = caps.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray();
        return new(name, result.Value, capabilities);
    }

    public async Task<JsonElement> GenerateAsync(GenerationInput input, CancellationToken cancellationToken) =>
        ValidateGeneration((await SendAsync(HttpMethod.Post, "api/generate", GeneratePayload(input, false), false, cancellationToken))!.Value, false);

    public async Task<JsonElement> ChatAsync(ChatInput input, CancellationToken cancellationToken) =>
        ValidateGeneration((await SendAsync(HttpMethod.Post, "api/chat", ChatPayload(input, false), false, cancellationToken))!.Value, true);

    public IAsyncEnumerable<JsonElement> StreamGenerateAsync(GenerationInput input, CancellationToken cancellationToken) =>
        StreamAsync("api/generate", GeneratePayload(input, true), false, cancellationToken);

    public IAsyncEnumerable<JsonElement> StreamChatAsync(ChatInput input, CancellationToken cancellationToken) =>
        StreamAsync("api/chat", ChatPayload(input, true), true, cancellationToken);

    private static object GeneratePayload(GenerationInput input, bool stream) =>
        new { model = input.Model, prompt = input.Prompt, stream, format = input.Format, options = input.Options, images = input.Images };
    private static object ChatPayload(ChatInput input, bool stream) =>
        new { model = input.Model, messages = input.Messages, stream, format = input.Format, options = input.Options };

    private async Task<JsonElement?> SendAsync(HttpMethod method, string path, object? body, bool optional, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (body is not null) request.Content = JsonContent.Create(body, options: new JsonSerializerOptions(Json) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (optional && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented) return null;
            EnsureSuccess(response);
            await using var content = await response.Content.ReadAsStreamAsync(cts.Token);
            using var document = await JsonDocument.ParseAsync(content, cancellationToken: cts.Token);
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw InvalidResponse();
            return document.RootElement.Clone();
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        { throw new ApiException(504, "ollama_timeout", "The Ollama request timed out.", ex); }
        catch (HttpRequestException ex) { throw new ApiException(503, "ollama_unavailable", "Unable to connect to the Ollama service.", ex); }
        catch (IOException ex) { throw new ApiException(502, "ollama_response_interrupted", "The Ollama response was interrupted.", ex); }
        catch (JsonException ex) { throw new ApiException(502, "invalid_ollama_response", "Ollama returned an invalid response.", ex); }
    }

    private async IAsyncEnumerable<JsonElement> StreamAsync(string path, object payload, bool chat, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(payload, options: new JsonSerializerOptions(Json) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }) };
        HttpResponseMessage response;
        try { response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token); }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested) { throw new ApiException(504, "ollama_timeout", "The Ollama request timed out.", ex); }
        catch (HttpRequestException ex) { throw new ApiException(503, "ollama_unavailable", "Unable to connect to the Ollama service.", ex); }
        using (response)
        {
            EnsureSuccess(response);
            Stream stream;
            try { stream = await response.Content.ReadAsStreamAsync(cts.Token); }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested) { throw new ApiException(504, "ollama_timeout", "The Ollama request timed out.", ex); }
            catch (IOException ex) { throw new ApiException(502, "stream_interrupted", "The Ollama stream was interrupted.", ex); }
            await using var responseStream = stream;
            using var reader = new StreamReader(responseStream);
            var done = false;
            while (true)
            {
                string? line;
                try { line = await reader.ReadLineAsync(cts.Token); }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested) { throw new ApiException(504, "ollama_timeout", "The Ollama request timed out.", ex); }
                catch (IOException ex) { throw new ApiException(502, "stream_interrupted", "The Ollama stream was interrupted.", ex); }
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonElement item;
                try { using var doc = JsonDocument.Parse(line); item = ValidateGeneration(doc.RootElement.Clone(), chat); }
                catch (JsonException ex) { throw new ApiException(502, "invalid_ollama_response", "Ollama returned an invalid response.", ex); }
                done = item.TryGetProperty("done", out var d) && d.ValueKind == JsonValueKind.True;
                yield return item;
                if (done) break;
            }
            if (!done) throw new ApiException(502, "stream_interrupted", "The Ollama stream ended before completion.");
        }
    }

    private static JsonElement ValidateGeneration(JsonElement result, bool chat)
    {
        if (result.ValueKind != JsonValueKind.Object || result.TryGetProperty("error", out _)) throw InvalidResponse();
        if (chat)
        {
            if (!result.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object ||
                !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String) throw InvalidResponse();
        }
        else if (!result.TryGetProperty("response", out var text) || text.ValueKind != JsonValueKind.String) throw InvalidResponse();
        return result;
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        var status = response.StatusCode == HttpStatusCode.NotFound ? 404 : response.StatusCode == HttpStatusCode.BadRequest ? 400 : 502;
        throw new ApiException(status, "ollama_http_error", $"Ollama returned HTTP {(int)response.StatusCode}.");
    }
    private static ApiException InvalidResponse() => new(502, "invalid_ollama_response", "Ollama returned an unexpected response.");
}
