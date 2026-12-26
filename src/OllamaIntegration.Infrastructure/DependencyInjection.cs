using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OllamaIntegration.Application;

namespace OllamaIntegration.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddOllamaIntegration(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<OllamaOptions>().Bind(configuration.GetSection(OllamaOptions.Section))
            .Validate(o => Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var u) &&
                (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps) &&
                string.IsNullOrEmpty(u.UserInfo) && string.IsNullOrEmpty(u.Query) && string.IsNullOrEmpty(u.Fragment),
                "Ollama BaseUrl must be an absolute HTTP(S) URL without credentials, query or fragment.")
            .Validate(o => o.RequestTimeoutSeconds is > 0 and <= 86400, "Invalid request timeout.")
            .Validate(o => o.MaximumImageSizeInMB is > 0 and <= 100, "Invalid image size limit.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ErrorDirectory), "Error directory is required.")
            .ValidateOnStart();
        services.AddHttpClient<OllamaClient>((sp, http) =>
        {
            var options = sp.GetRequiredService<IOptions<OllamaOptions>>().Value;
            http.BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/");
            http.Timeout = Timeout.InfiniteTimeSpan;
        });
        services.AddTransient<IModelDiscovery>(sp => sp.GetRequiredService<OllamaClient>());
        services.AddTransient<IModelProvider>(sp => sp.GetRequiredService<OllamaClient>());
        services.AddTransient<IModelCapabilityProvider, OllamaCapabilityProvider>();
        services.AddTransient(sp =>
        {
            var o = sp.GetRequiredService<IOptions<OllamaOptions>>().Value;
            return new ModelPolicy(o.DefaultModel, o.EnableStreaming, o.MaximumImageSizeInMB * 1024L * 1024L);
        });
        services.AddTransient<ModelService>();
        services.AddSingleton<IExceptionFileLogger, ExceptionFileLogger>();
        return services;
    }
}
