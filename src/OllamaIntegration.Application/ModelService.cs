using System.Text.Json;

namespace OllamaIntegration.Application;

/// <summary>Validates requests and coordinates model selection and generation.</summary>
public sealed class ModelService(IModelDiscovery discovery, IModelProvider provider, IModelCapabilityProvider capabilities, ModelPolicy policy)
{
    public async Task<HealthResponse> HealthAsync(CancellationToken cancellationToken)
    {
        await discovery.ListAsync(cancellationToken);
        var version = await discovery.GetVersionAsync(cancellationToken);
        return new(true, version, "Ollama is reachable.");
    }

    public Task<IReadOnlyList<ModelSummary>> ListAsync(CancellationToken cancellationToken) => discovery.ListAsync(cancellationToken);

    public async Task<ModelDetails> DetailsAsync(string model, CancellationToken cancellationToken)
    {
        var selected = await SelectModelAsync(model, cancellationToken);
        return await discovery.GetAsync(selected, cancellationToken)
            ?? new ModelDetails(selected, JsonSerializer.SerializeToElement(new { }), null);
    }

    public async Task<GenerationInput> PrepareGenerateAsync(GenerateRequest request, CancellationToken cancellationToken)
    {
        ValidatePrompt(request.Prompt);
        ValidateFormat(request.ResponseFormat, request.Options, request.Stream);
        var model = await SelectModelAsync(request.Model, cancellationToken);
        return new(model, request.Prompt!, request.Stream, request.ResponseFormat, request.Options);
    }

    public async Task<ChatInput> PrepareChatAsync(ChatRequest request, CancellationToken cancellationToken)
    {
        if (request.Messages is not { Count: > 0 } || request.Messages.Any(m => m is null || m.Role is not ("system" or "user" or "assistant") || string.IsNullOrWhiteSpace(m.Content)))
            throw Invalid("Messages must contain non-empty system, user or assistant messages.");
        ValidateFormat(request.ResponseFormat, request.Options, request.Stream);
        var model = await SelectModelAsync(request.Model, cancellationToken);
        return new(model, request.Messages, request.Stream, request.ResponseFormat, request.Options);
    }

    public async Task<GenerationInput> PrepareVisionAsync(VisionRequest request, CancellationToken cancellationToken)
    {
        ValidatePrompt(request.Prompt);
        ValidateFormat(null, null, request.Stream);
        if (string.IsNullOrWhiteSpace(request.ImageBase64))
            throw Invalid("An image encoded as Base64 is required.");
        if (request.ImageBase64.LongCount(c => c is not (' ' or '\t' or '\r' or '\n')) > ((policy.MaximumImageBytes + 2L) / 3L) * 4L)
            throw new ApiException(413, "image_too_large", "The image exceeds the configured size limit.");
        byte[] image;
        try { image = Convert.FromBase64String(request.ImageBase64); }
        catch (FormatException) { throw Invalid("The image must be valid Base64."); }
        if (image.Length > policy.MaximumImageBytes)
            throw new ApiException(413, "image_too_large", "The image exceeds the configured size limit.");
        if (!IsSupportedImage(image))
            throw Invalid("The image must be a PNG, JPEG, GIF, or WebP file.");
        var model = await SelectModelAsync(request.Model, cancellationToken);
        if (await capabilities.SupportsAsync(model, "vision", cancellationToken) == false)
            throw new ApiException(422, "unsupported_capability", "The selected model does not advertise vision support.");
        return new(model, request.Prompt!, request.Stream, null, null, [request.ImageBase64]);
    }

    public Task<JsonElement> GenerateAsync(GenerationInput input, CancellationToken cancellationToken) => provider.GenerateAsync(input, cancellationToken);
    public Task<JsonElement> ChatAsync(ChatInput input, CancellationToken cancellationToken) => provider.ChatAsync(input, cancellationToken);
    public IAsyncEnumerable<JsonElement> StreamGenerateAsync(GenerationInput input, CancellationToken cancellationToken) => provider.StreamGenerateAsync(input, cancellationToken);
    public IAsyncEnumerable<JsonElement> StreamChatAsync(ChatInput input, CancellationToken cancellationToken) => provider.StreamChatAsync(input, cancellationToken);

    private async Task<string> SelectModelAsync(string? requested, CancellationToken cancellationToken)
    {
        var models = await discovery.ListAsync(cancellationToken);
        var name = string.IsNullOrWhiteSpace(requested) ? policy.DefaultModel : requested.Trim();
        if (string.IsNullOrWhiteSpace(name))
            return models.OrderBy(m => m.Name, StringComparer.Ordinal).FirstOrDefault()?.Name
                ?? throw new ApiException(404, "model_not_found", "No Ollama models are available. Pull a model first.");
        return models.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)
            || (name.LastIndexOf(':') < name.LastIndexOf('/') + 1 && string.Equals(m.Name, name + ":latest", StringComparison.OrdinalIgnoreCase)))?.Name
            ?? throw new ApiException(404, "model_not_found", "The requested model is not available.");
    }

    private void ValidateFormat(string? format, JsonElement? options, bool stream)
    {
        if (format is not null and not "json")
            throw Invalid("Response format must be 'json' when specified.");
        if (options.HasValue && options.Value.ValueKind != JsonValueKind.Object)
            throw Invalid("Options must be a JSON object.");
        if (stream && !policy.EnableStreaming)
            throw new ApiException(422, "streaming_disabled", "Streaming is disabled.");
    }

    private static void ValidatePrompt(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) throw Invalid("A non-empty prompt is required.");
    }

    private static ApiException Invalid(string message) => new(400, "invalid_request", message);

    private static bool IsSupportedImage(byte[] b) =>
        b.Length >= 8 && b.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
        || b.Length >= 3 && b[0] == 255 && b[1] == 216 && b[2] == 255
        || b.Length >= 6 && (b.AsSpan(0, 6).SequenceEqual("GIF87a"u8) || b.AsSpan(0, 6).SequenceEqual("GIF89a"u8))
        || b.Length >= 12 && b.AsSpan(0, 4).SequenceEqual("RIFF"u8) && b.AsSpan(8, 4).SequenceEqual("WEBP"u8);
}

public sealed record ModelPolicy(string? DefaultModel, bool EnableStreaming, long MaximumImageBytes);
