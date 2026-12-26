using Microsoft.Extensions.Options;
using OllamaIntegration.Application;

namespace OllamaIntegration.Infrastructure;

public sealed class OllamaCapabilityProvider(IModelDiscovery discovery, IOptions<OllamaOptions> options) : IModelCapabilityProvider
{
    public async Task<bool?> SupportsAsync(string model, string capability, CancellationToken cancellationToken)
    {
        if (!options.Value.EnableCapabilityDetection) return null;
        var details = await discovery.GetAsync(model, cancellationToken);
        return details?.Capabilities is null ? null : details.Capabilities.Contains(capability, StringComparer.OrdinalIgnoreCase);
    }
}
