using System.Text.Json;

namespace OllamaIntegration.Application;

public sealed record ModelSummary(string Name, long? Size, DateTimeOffset? ModifiedAt, JsonElement? Details);
public sealed record ModelDetails(string Name, JsonElement Metadata, IReadOnlyList<string>? Capabilities);
public sealed record HealthResponse(bool Available, string? Version, string Message);
public sealed record ChatMessage(string Role, string Content);
public sealed record GenerateRequest(string? Prompt, string? Model, bool Stream = false, string? ResponseFormat = null, JsonElement? Options = null);
public sealed record ChatRequest(string? Model, IReadOnlyList<ChatMessage>? Messages, bool Stream = false, string? ResponseFormat = null, JsonElement? Options = null);
public sealed record VisionRequest(string? Prompt, string? ImageBase64, string? Model, bool Stream = false);
public sealed record GenerationInput(string Model, string Prompt, bool Stream, string? Format, JsonElement? Options, IReadOnlyList<string>? Images = null);
public sealed record ChatInput(string Model, IReadOnlyList<ChatMessage> Messages, bool Stream, string? Format, JsonElement? Options);

/// <summary>Discovers models exposed by a model runtime.</summary>
public interface IModelDiscovery
{
    Task<string?> GetVersionAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<ModelSummary>> ListAsync(CancellationToken cancellationToken);
    Task<ModelDetails?> GetAsync(string name, CancellationToken cancellationToken);
}

/// <summary>Adapts runtime generation APIs without imposing a fixed output schema.</summary>
public interface IModelProvider
{
    Task<JsonElement> GenerateAsync(GenerationInput input, CancellationToken cancellationToken);
    Task<JsonElement> ChatAsync(ChatInput input, CancellationToken cancellationToken);
    IAsyncEnumerable<JsonElement> StreamGenerateAsync(GenerationInput input, CancellationToken cancellationToken);
    IAsyncEnumerable<JsonElement> StreamChatAsync(ChatInput input, CancellationToken cancellationToken);
}

/// <summary>Resolves metadata-backed capability support. Null means unknown.</summary>
public interface IModelCapabilityProvider
{
    Task<bool?> SupportsAsync(string model, string capability, CancellationToken cancellationToken);
}

public sealed class ApiException : Exception
{
    public ApiException(int statusCode, string code, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }
    public string Code { get; }
}
