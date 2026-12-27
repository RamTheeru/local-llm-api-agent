using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Cors.Infrastructure;
using OllamaIntegration.Api;
using OllamaIntegration.Application;
using OllamaIntegration.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddOllamaIntegration(builder.Configuration);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
if (allowedOrigins.Any(origin =>
        !Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
        (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
        uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)))
{
    throw new InvalidOperationException("Cors:AllowedOrigins must contain only absolute HTTP(S) origins without paths, queries, or fragments.");
}
builder.Services.AddCors(options => options.AddPolicy("Frontend", policy =>
    policy.WithOrigins(allowedOrigins).AllowAnyHeader().AllowAnyMethod()));
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.PropertyNameCaseInsensitive = true);
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = 140 * 1024 * 1024);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 140 * 1024 * 1024);
var app = builder.Build();
app.UseRouting();
app.UseCors("Frontend");
app.UseMiddleware<ErrorMiddleware>();
app.UseSwagger();
app.UseSwaggerUI();

var api = app.MapGroup("/api/ollama")
    .RequireCors("Frontend")
    .WithMetadata(new ProducesResponseTypeAttribute(typeof(ErrorResponse), 400),
        new ProducesResponseTypeAttribute(typeof(ErrorResponse), 404),
        new ProducesResponseTypeAttribute(typeof(ErrorResponse), 422),
        new ProducesResponseTypeAttribute(typeof(ErrorResponse), 502),
        new ProducesResponseTypeAttribute(typeof(ErrorResponse), 503),
        new ProducesResponseTypeAttribute(typeof(ErrorResponse), 504));
api.MapGet("/health", async (ModelService service, CancellationToken ct) => Results.Ok(await service.HealthAsync(ct)))
    .WithName("OllamaHealth").WithSummary("Check Ollama connectivity and version");
api.MapGet("/models", async (ModelService service, CancellationToken ct) => Results.Ok(await service.ListAsync(ct)))
    .WithName("ListModels").WithSummary("List installed models");
api.MapGet("/models/{**modelName}", async (string modelName, ModelService service, HttpContext context, CancellationToken ct) =>
{
    var details = await service.DetailsAsync(modelName, ct);
    context.Items["model"] = details.Name;
    return Results.Ok(details);
}).WithName("ModelDetails").WithSummary("Get model metadata and advertised capabilities");
api.MapPost("/generate", async (GenerateRequest request, ModelService service, HttpContext context, CancellationToken ct) =>
{
    var input = await service.PrepareGenerateAsync(request, ct);
    context.Items["model"] = input.Model;
    if (input.Stream) await StreamAsync(context, service.StreamGenerateAsync(input, ct), ct);
    else await context.Response.WriteAsJsonAsync(await service.GenerateAsync(input, ct), ct);
}).WithName("Generate").WithSummary("Generate text or structured JSON; stream as NDJSON when requested").Produces<JsonElement>();
api.MapPost("/chat", async (ChatRequest request, ModelService service, HttpContext context, CancellationToken ct) =>
{
    var input = await service.PrepareChatAsync(request, ct);
    context.Items["model"] = input.Model;
    if (input.Stream) await StreamAsync(context, service.StreamChatAsync(input, ct), ct);
    else await context.Response.WriteAsJsonAsync(await service.ChatAsync(input, ct), ct);
}).WithName("Chat").WithSummary("Generate a chat completion; stream as NDJSON when requested").Produces<JsonElement>();
api.MapPost("/vision", async (VisionRequest request, ModelService service, HttpContext context, CancellationToken ct) =>
{
    var input = await service.PrepareVisionAsync(request, ct);
    context.Items["model"] = input.Model;
    if (input.Stream) await StreamAsync(context, service.StreamGenerateAsync(input, ct), ct);
    else await context.Response.WriteAsJsonAsync(await service.GenerateAsync(input, ct), ct);
}).WithName("Vision").WithSummary("Analyze a Base64-encoded image with a vision-capable model").Produces<JsonElement>().Produces<ErrorResponse>(413);
app.Run();

static async Task StreamAsync(HttpContext context, IAsyncEnumerable<JsonElement> items, CancellationToken ct)
{
    context.Response.ContentType = "application/x-ndjson";
    await foreach (var item in items.WithCancellation(ct))
    {
        await context.Response.WriteAsync(item.GetRawText() + "\n", ct);
        await context.Response.Body.FlushAsync(ct);
    }
}

public partial class Program;
