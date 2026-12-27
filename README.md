# Ollama Integration API

A .NET 8 API for a separately installed Ollama server. The API does not install or start Ollama, download models, or require a particular model or GPU.

## Architecture

The API owns HTTP and exception middleware. The application project validates requests, selects models and orchestrates provider-independent discovery, capabilities and generation contracts. The infrastructure project adapts Ollama's native HTTP API, configuration and diagnostic file storage. Dependencies point inward; the HTTP client uses `IHttpClientFactory`. No retries are performed.

The Ollama adapter uses `/api/tags`, `/api/version`, `/api/show`, `/api/generate` and `/api/chat`. Version and show are optional when the server returns 404, 405 or 501. A rejected `/api/show` request is retried once with the older `name` field. `/api/show` capabilities are used when present; absence means **unknown**, not unsupported. Vision requests are rejected if the model explicitly lacks `vision`; when support is unknown they are forwarded and Ollama decides. This is not a guarantee of compatibility with every version or model.

Model selection: an explicit name wins, then `Ollama:DefaultModel`; otherwise the lexicographically first installed model name is selected. An untagged name matches its `:latest` tag. The configured default must be installed. No model is downloaded automatically.

Text, chat and image understanding use Ollama. Image and video **generation are not implemented**: they require a compatible, separately integrated engine. To add an engine, implement capability-specific interfaces in the application layer, register an adapter in infrastructure and expose an application service/endpoint; do not make Ollama's text endpoint fabricate media. Implement `IModelProvider`, `IModelDiscovery` and `IModelCapabilityProvider` to replace the current runtime adapter.

## Setup

Install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) and a compatible [Ollama](https://ollama.com/) installation. Start Ollama and pull at least one model using its own documentation. Then:

```sh
dotnet restore OllamaIntegration.sln
dotnet build OllamaIntegration.sln
dotnet test OllamaIntegration.sln
dotnet run --project src/OllamaIntegration.Api --urls http://localhost:5000
```

Open `http://localhost:5000/swagger` for OpenAPI and interactive requests. Tests use an in-memory Ollama HTTP handler, not a local model. Examples below use port 5000.

## Configuration

Configure `src/OllamaIntegration.Api/appsettings.json` or standard ASP.NET Core environment variables (for example `Ollama__BaseUrl=http://localhost:11434`).

For browser clients, configure an exact CORS allowlist for the frontend's **origin** (scheme, hostname and optional port only; no path or trailing route). Example:

```json
"Cors": {
  "AllowedOrigins": ["https://your-frontend.example"]
}
```

In deployment environments this can be set with `Cors__AllowedOrigins__0=https://your-frontend.example`. Add each trusted frontend origin as its own entry. Do not use `*` as a workaround; the API intentionally does not allow every website. CORS is not authentication and does not protect the API from non-browser clients. If a browser uses a temporary preview hostname, update the deployment configuration whenever that hostname changes.

| Key | Default | Description |
| --- | --- | --- |
| `Ollama:BaseUrl` | `http://localhost:11434` | Absolute HTTP(S) URL; credentials, query and fragment are rejected. |
| `Ollama:RequestTimeoutSeconds` | `300` | Total timeout per Ollama HTTP request, including streaming. |
| `Ollama:DefaultModel` | empty | Optional installed model name. |
| `Ollama:EnableStreaming` | `true` | Allow streaming requests. |
| `Ollama:EnableCapabilityDetection` | `true` | Query model metadata before vision requests. |
| `Ollama:MaximumImageSizeInMB` | `10` | Maximum decoded image size, 1–100 MiB. |
| `Ollama:ErrorDirectory` | `error` | Relative to the API content root or an absolute path. |
| `Ollama:EnableDetailedErrorLogging` | `true` | Include stack traces in diagnostic files. |

Configuration is validated at startup. Restrict access to the error directory and monitor application logs for file-write failures. The API has **no authentication or authorization**: bind it to a trusted interface, or place it behind an authenticated reverse proxy before exposing it. Use TLS and appropriate proxy request limits where traffic crosses an untrusted network. Ollama requests, prompts and generated content may contain sensitive information.

## API

All bodies are JSON. Model names containing slashes can be supplied as the remainder of the model information path.

```sh
curl http://localhost:5000/api/ollama/health
curl http://localhost:5000/api/ollama/models
curl http://localhost:5000/api/ollama/models/example:latest
curl http://localhost:5000/api/ollama/generate -H 'Content-Type: application/json' \
  -d '{"prompt":"Explain AI simply","responseFormat":"json","options":{}}'
curl http://localhost:5000/api/ollama/chat -H 'Content-Type: application/json' \
  -d '{"messages":[{"role":"system","content":"Be concise"},{"role":"user","content":"Explain .NET 8"}]}'
curl -N http://localhost:5000/api/ollama/generate -H 'Content-Type: application/json' \
  -d '{"prompt":"Hello","stream":true}'
```

`model`, `stream`, `responseFormat` and `options` are optional for generate and chat. `responseFormat` is either omitted or `"json"`; options are passed through as an object to Ollama. Chat accepts `system`, `user`, and `assistant` messages in order. Non-streaming generation and chat return the corresponding Ollama JSON response, including its metadata. For example:

```json
{"model":"example:latest","response":"Hello!","done":true}
```

Vision accepts `{"prompt":"Describe this","model":"optional","imageBase64":"..."}` at `POST /api/ollama/vision`. The Base64 must contain raw PNG, JPEG, GIF, or WebP bytes (not a data URL). The API verifies signatures and decoded size, not full image integrity; Ollama performs decoding. The configured size limit applies before forwarding. Base64 requires additional memory and requests have a 140 MiB server limit. Multipart uploads are not supported. Vision can also stream.

Streaming responses use `application/x-ndjson`: each line is an Ollama response chunk, and a successful stream ends with a chunk whose `done` is true. Once HTTP headers are sent, failures cannot change the status code: the last line instead contains the structured error object below. Clients must check the final chunk and must not interpret a truncated connection as success. Cancellation propagates to Ollama.

## Errors and diagnostics

Before a response starts, errors use an appropriate HTTP status and JSON body, for example:

```json
{"success":false,"errorId":"e8cfd5dc60fe456ca136e043bb0a0000","code":"model_not_found","message":"The requested model is not available.","timestamp":"2026-12-26T11:50:30+00:00"}
```

Each error handled by the API middleware attempts one unique UTF-8 diagnostic file under `error/YYYY-MM-DD/`, using a timestamp and GUID. Files contain the error ID, timestamp, exception and inner exception types, safe message, stack traces when enabled, request path, method, trace ID, operation, endpoint and selected model when available. Model route values, prompts, images and upstream error bodies are not recorded. Messages from unexpected exceptions are redacted; stack traces and paths can still reveal operational details. If writing fails, the application logs the failure without recursively invoking the file logger; therefore a file cannot be guaranteed when the directory is unavailable. Errors before the request pipeline starts, such as invalid startup configuration, are reported by the host rather than the middleware.

Typical statuses: 400 invalid input or upstream bad request, 404 missing model, 413 oversized image, 422 unsupported capability or disabled streaming, 502 invalid/upstream response, 503 Ollama unavailable, and 504 timeout. A connection error cannot distinguish a stopped service from an uninstalled one. Ollama model metadata and response fields vary by version.
