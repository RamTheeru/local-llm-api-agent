using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OllamaIntegration.Application;
using OllamaIntegration.Infrastructure;

namespace OllamaIntegration.UnitTests;

public sealed class ExceptionFileLoggerTests
{
    [Fact]
    public async Task WritesDistinctFilesConcurrentlyAndRedactsSensitiveMessages()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var logger = Create(root);
            var ids = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => logger.LogAsync(
                new ApiException(503, "failed", "Safe message", new Exception("secret")),
                new("/api/ollama/generate", "POST", "trace", "generate", "model"))));
            Assert.Equal(20, ids.Distinct().Count());
            var files = Directory.GetFiles(root, "*.txt", SearchOption.AllDirectories);
            Assert.Equal(20, files.Length);
            var text = await File.ReadAllTextAsync(files[0]);
            Assert.Contains("Safe message", text);
            Assert.Contains("Inner exception:", text);
            Assert.DoesNotContain("secret", text);
            Assert.Contains("Trace ID: trace", text);
            Assert.Contains("Ollama endpoint: http://localhost:11434/", text);
            Assert.Contains("Model: model", text);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task LoggingFailureReturnsIdWithoutThrowing()
    {
        var file = Path.GetTempFileName();
        try { Assert.NotEmpty(await Create(file).LogAsync(new Exception("secret"), new("/", "GET", "trace", "test", null))); }
        finally { File.Delete(file); }
    }

    private static ExceptionFileLogger Create(string root) => new(Options.Create(new OllamaOptions { ErrorDirectory = root }), new TestEnvironment(), NullLogger<ExceptionFileLogger>.Instance);
    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
