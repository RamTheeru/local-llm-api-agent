using System.Text.Json;
using OllamaIntegration.Application;

namespace OllamaIntegration.UnitTests;

public sealed class ModelServiceTests
{
    private readonly FakeRuntime runtime = new();
    private ModelService Create(string? model = null, bool streaming = true) => new(runtime, runtime, runtime, new(model, streaming, 16));

    [Fact]
    public async Task SelectsModelsDeterministicallyAndHonorsExplicitAndDefault()
    {
        var service = Create();
        Assert.Equal("alpha:latest", (await service.PrepareGenerateAsync(new("hello", null), default)).Model);
        Assert.Equal("zeta:latest", (await service.PrepareGenerateAsync(new("hello", "zeta"), default)).Model);
        Assert.Equal("zeta:latest", (await Create("zeta").PrepareGenerateAsync(new("hello", null), default)).Model);
    }

    [Fact]
    public async Task RejectsMissingModelAndInvalidRequests()
    {
        var service = Create();
        Assert.Equal("model_not_found", (await Assert.ThrowsAsync<ApiException>(() => service.PrepareGenerateAsync(new("hello", "missing"), default))).Code);
        Assert.Equal("invalid_request", (await Assert.ThrowsAsync<ApiException>(() => service.PrepareGenerateAsync(new(" ", null), default))).Code);
        Assert.Equal("invalid_request", (await Assert.ThrowsAsync<ApiException>(() => service.PrepareChatAsync(new(null, [new("tool", "hello")]), default))).Code);
        Assert.Equal("streaming_disabled", (await Assert.ThrowsAsync<ApiException>(() => Create(streaming: false).PrepareGenerateAsync(new("hi", null, true), default))).Code);
    }

    [Fact]
    public async Task VisionUsesMetadataAndValidatesImage()
    {
        var service = Create();
        var image = Convert.ToBase64String(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        runtime.Support = false;
        Assert.Equal("unsupported_capability", (await Assert.ThrowsAsync<ApiException>(() => service.PrepareVisionAsync(new("describe", image, null), default))).Code);
        runtime.Support = null;
        Assert.Single((await service.PrepareVisionAsync(new("describe", image, null), default)).Images!);
        Assert.Equal("invalid_request", (await Assert.ThrowsAsync<ApiException>(() => service.PrepareVisionAsync(new("describe", "bad!", null), default))).Code);
        Assert.Equal("invalid_request", (await Assert.ThrowsAsync<ApiException>(() => service.PrepareVisionAsync(new("describe", Convert.ToBase64String(new byte[8]), null), default))).Code);
        Assert.Equal("image_too_large", (await Assert.ThrowsAsync<ApiException>(() => service.PrepareVisionAsync(new("describe", Convert.ToBase64String(new byte[20]), null), default))).Code);
    }

    [Fact]
    public async Task VisionAcceptsJpegImages()
    {
        var jpeg = Convert.ToBase64String(new byte[] { 255, 216, 255, 217 });
        var input = await Create().PrepareVisionAsync(new("describe", jpeg, null), default);

        Assert.Equal(jpeg, Assert.Single(input.Images!));
    }

    [Fact]
    public async Task AcceptsWrappedBase64AtSizeLimitAndRejectsOversizedImages()
    {
        var image = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 0, 0, 0, 0, 0 };
        var encoded = Convert.ToBase64String(image);
        var wrapped = encoded[..8] + "\r\n\t " + encoded[8..];
        Assert.Equal(wrapped, Assert.Single((await Create().PrepareVisionAsync(new("describe", wrapped, null), default)).Images!));
        Assert.Equal("image_too_large", (await Assert.ThrowsAsync<ApiException>(() =>
            Create().PrepareVisionAsync(new("describe", Convert.ToBase64String([.. image, 0]), null), default))).Code);
    }

    [Fact]
    public async Task SelectsRegistryModelsWithPortsAndExplicitTags()
    {
        runtime.Models = [new("localhost:5000/team/model:latest", null, null, null), new("localhost:5000/team/model:v1", null, null, null)];
        var service = Create();
        const string model = "localhost:5000/team/model";
        const string latest = model + ":latest";
        var image = Convert.ToBase64String(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        Assert.Equal(latest, (await service.PrepareGenerateAsync(new("hello", model), default)).Model);
        Assert.Equal(latest, (await service.PrepareChatAsync(new(model, [new("user", "hello")]), default)).Model);
        Assert.Equal(latest, (await service.PrepareVisionAsync(new("describe", image, model), default)).Model);
        Assert.Equal(latest, (await service.DetailsAsync(model, default)).Name);
        Assert.Equal(model + ":v1", (await service.PrepareGenerateAsync(new("hello", model + ":v1"), default)).Model);
        Assert.Equal("model_not_found", (await Assert.ThrowsAsync<ApiException>(() => service.DetailsAsync(model + ":missing", default))).Code);
    }

    private sealed class FakeRuntime : IModelDiscovery, IModelProvider, IModelCapabilityProvider
    {
        public bool? Support { get; set; }
        public IReadOnlyList<ModelSummary> Models { get; set; } = [new("zeta:latest", null, null, null), new("alpha:latest", null, null, null)];
        public Task<bool?> SupportsAsync(string model, string capability, CancellationToken cancellationToken) => Task.FromResult(Support);
        public Task<string?> GetVersionAsync(CancellationToken cancellationToken) => Task.FromResult<string?>("1");
        public Task<IReadOnlyList<ModelSummary>> ListAsync(CancellationToken cancellationToken) => Task.FromResult(Models);
        public Task<ModelDetails?> GetAsync(string name, CancellationToken cancellationToken) => Task.FromResult<ModelDetails?>(null);
        public Task<JsonElement> GenerateAsync(GenerationInput input, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<JsonElement> ChatAsync(ChatInput input, CancellationToken cancellationToken) => throw new NotImplementedException();
        public IAsyncEnumerable<JsonElement> StreamGenerateAsync(GenerationInput input, CancellationToken cancellationToken) => throw new NotImplementedException();
        public IAsyncEnumerable<JsonElement> StreamChatAsync(ChatInput input, CancellationToken cancellationToken) => throw new NotImplementedException();
    }
}
