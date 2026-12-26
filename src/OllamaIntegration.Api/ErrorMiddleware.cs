using System.Text.Json;
using OllamaIntegration.Application;
using OllamaIntegration.Infrastructure;

namespace OllamaIntegration.Api;

public sealed record ErrorResponse(bool Success, string ErrorId, string Code, string Message, DateTimeOffset Timestamp);

public sealed class ErrorMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, IExceptionFileLogger fileLogger)
    {
        try { await next(context); }
        catch (Exception ex)
        {
            var operation = context.GetEndpoint()?.DisplayName ?? "request";
            var path = context.Request.RouteValues.ContainsKey("modelName")
                ? "/api/ollama/models/{modelName}" : context.Request.Path.Value ?? "/";
            var errorId = await fileLogger.LogAsync(ex, new ErrorContext(
                path, context.Request.Method, context.TraceIdentifier, operation,
                context.Items["model"] as string));
            if (context.RequestAborted.IsCancellationRequested) return;
            var api = ex as ApiException;
            var status = api?.StatusCode ?? (ex is BadHttpRequestException bad ? bad.StatusCode : 500);
            var message = api?.Message ?? (status == 400 ? "Invalid request payload." : "An unexpected error occurred.");
            var error = new ErrorResponse(false, errorId, api?.Code ?? "request_error", message, DateTimeOffset.Now);
            if (context.Response.HasStarted)
            {
                if (!context.Response.ContentType?.StartsWith("application/x-ndjson", StringComparison.OrdinalIgnoreCase) ?? true) { context.Abort(); return; }
                await context.Response.WriteAsync(JsonSerializer.Serialize(error, new JsonSerializerOptions(JsonSerializerDefaults.Web)) + "\n", context.RequestAborted);
                return;
            }
            context.Response.Clear();
            context.Response.StatusCode = status;
            await context.Response.WriteAsJsonAsync(error, context.RequestAborted);
        }
    }
}
