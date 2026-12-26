using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OllamaIntegration.Application;

namespace OllamaIntegration.Infrastructure;

public sealed record ErrorContext(string Path, string Method, string TraceId, string Operation, string? Model);

/// <summary>Persists one diagnostic record per reported error occurrence.</summary>
public interface IExceptionFileLogger
{
    Task<string> LogAsync(Exception exception, ErrorContext context, CancellationToken cancellationToken = default);
}

public sealed class ExceptionFileLogger(IOptions<OllamaOptions> configuration, IHostEnvironment environment, ILogger<ExceptionFileLogger> logger) : IExceptionFileLogger
{
    public async Task<string> LogAsync(Exception exception, ErrorContext context, CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.Now;
        try
        {
            var options = configuration.Value;
            var directory = Path.IsPathRooted(options.ErrorDirectory) ? options.ErrorDirectory : Path.Combine(environment.ContentRootPath, options.ErrorDirectory);
            directory = Path.Combine(directory, now.ToString("yyyy-MM-dd"));
            Directory.CreateDirectory(directory);
            var endpoint = new Uri(options.BaseUrl).GetLeftPart(UriPartial.Path);
            var builder = new StringBuilder()
                .AppendLine($"Error ID: {id}")
                .AppendLine($"Timestamp: {now:O}")
                .AppendLine($"Exception type: {exception.GetType().FullName}")
                .AppendLine($"Exception message: {SafeMessage(exception)}")
                .AppendLine($"Stack trace: {(options.EnableDetailedErrorLogging ? exception.StackTrace : "[disabled]")}")
                .AppendLine($"Request path: {SafeField(context.Path)}")
                .AppendLine($"HTTP method: {SafeField(context.Method)}")
                .AppendLine($"Trace ID: {SafeField(context.TraceId)}")
                .AppendLine($"Operation: {SafeField(context.Operation)}")
                .AppendLine($"Ollama endpoint: {endpoint}")
                .AppendLine($"Model: {SafeField(context.Model ?? "[not selected]")}");
            for (var inner = exception.InnerException; inner is not null; inner = inner.InnerException)
                builder.AppendLine($"Inner exception: {inner.GetType().FullName}: {SafeMessage(inner)}")
                    .AppendLine($"Inner stack trace: {(options.EnableDetailedErrorLogging ? inner.StackTrace : "[disabled]")}");
            var filename = $"{now:yyyyMMdd_HHmmss_fff}_{id}_{exception.GetType().Name}.txt";
            await using var file = new FileStream(Path.Combine(directory, filename), FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous);
            await using var writer = new StreamWriter(file, new UTF8Encoding(false));
            await writer.WriteAsync(builder.ToString().AsMemory(), cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError("Unable to write error file {ErrorId}; failure type {FailureType}.", id, ex.GetType().Name);
        }
        return id;
    }

    private static string SafeMessage(Exception exception) => exception is ApiException ? exception.Message : "[redacted]";
    private static string SafeField(string value) => new(value.Take(512).Select(c => char.IsControl(c) ? ' ' : c).ToArray());
}
