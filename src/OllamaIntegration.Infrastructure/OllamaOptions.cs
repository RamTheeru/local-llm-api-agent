namespace OllamaIntegration.Infrastructure;

public sealed class OllamaOptions
{
    public const string Section = "Ollama";
    public string BaseUrl { get; set; } = "http://localhost:11434";
    public string DefaultModel { get; set; } = "";
    public int RequestTimeoutSeconds { get; set; } = 300;
    public bool EnableStreaming { get; set; } = true;
    public bool EnableCapabilityDetection { get; set; } = true;
    public int MaximumImageSizeInMB { get; set; } = 10;
    public string ErrorDirectory { get; set; } = "error";
    public bool EnableDetailedErrorLogging { get; set; } = true;
}
