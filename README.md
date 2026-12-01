# BlazorStandalone

This sample demonstrates how to integrate a **standalone Blazor WebAssembly** application with Aspire, enabling full observability (logs, traces) and service discovery without requiring a hosted Blazor Server backend.

## Overview

For **standalone** Blazor WebAssembly applications, there is no server-side Blazor host. This sample uses the `Aspire.Hosting.Blazor` package to automatically generate a **Gateway** (an ASP.NET Core + YARP reverse proxy) that:

- Serves the WASM static files under a path prefix (e.g., `/app/`)
- Exposes a `/_blazor/_configuration` endpoint with service URLs and OTLP settings
- Proxies API traffic to backend services via YARP
- Proxies OTLP telemetry from the browser to the Aspire dashboard

This enables:

- **Service Discovery** — resolve service endpoints at runtime
- **Distributed Tracing** — traces flow from browser → gateway → API → dashboard
- **Structured Logging** — client-side logs appear in Aspire dashboard

## Architecture

```mermaid
graph TB
    subgraph AppHost["Aspire AppHost"]
        Dashboard["Dashboard<br/>(OTLP + UI)"]
        Gateway["gateway<br/>(YARP reverse proxy)"]
        ApiService["apiservice<br/>(Web API)"]
    end

    subgraph Browser
        WASM["Blazor WebAssembly Client (.NET 11)<br/>• Fetches config from /_blazor/_configuration<br/>• Uses service discovery to resolve apiservice<br/>• Sends OTLP telemetry via gateway proxy"]
    end

    WASM -- "Static files +<br/>/_blazor/_configuration" --> Gateway
    WASM -- "/app/_otlp/* (OTLP proxy)" --> Gateway
    WASM -- "/app/_api/apiservice/* (API proxy)" --> Gateway
    Gateway -- "OTLP forward" --> Dashboard
    Gateway -- "HTTP reverse proxy" --> ApiService
```

## How It Works

### Step 1: AppHost Registers the WASM App and Gateway

The `Aspire.Hosting.Blazor` package provides `AddBlazorWasmApp` and `AddDotnetProjectBlazorGateway` APIs. Like the Aspire 17 templates, the AppHost references projects by path with `AddDotnetProject` instead of using project references. The AppHost declares the WASM app, its service dependencies, and the gateway:

```csharp
var builder = DistributedApplication.CreateBuilder(args);

var apiService = builder.AddDotnetProject("apiservice", "../BlazorStandalone.ApiService/BlazorStandalone.ApiService.csproj")
    .WithHttpHealthCheck("/health");

// Register the WASM app — the resource name becomes the URL path prefix (e.g., /app/)
var blazorApp = builder.AddBlazorWasmApp("app", "../BlazorStandalone/BlazorStandalone.csproj")
    .WithReference(apiService);

// The Gateway serves WASM files and proxies API + OTLP traffic
builder.AddDotnetProjectBlazorGateway("gateway")
    .WithExternalHttpEndpoints()
    .WithOtlpExporter(OtlpProtocol.HttpProtobuf)
    .WithBlazorClientApp(blazorApp);

builder.Build().Run();
```

At startup, the hosting layer:
1. Reads the WASM project's `staticwebassets.build.json` manifest to locate static files
2. Generates a `Gateway.cs` script that configures YARP routes for each WASM client
3. Builds a client configuration JSON with service URLs and OTLP settings
4. Launches the gateway as a project resource

### Step 2: Gateway Exposes Configuration Endpoint

The gateway serves a `/_blazor/_configuration` endpoint that returns the configuration needed by the WASM client:

```json
{
  "webAssembly": {
    "environment": {
      "services__apiservice__https__0": "https://localhost:63807/app/_api/apiservice",
      "services__apiservice__http__0": "https://localhost:63807/app/_api/apiservice",
      "OTEL_SERVICE_NAME": "app",
      "OTEL_EXPORTER_OTLP_ENDPOINT": "/app/_otlp",
      "OTEL_EXPORTER_OTLP_PROTOCOL": "http/protobuf"
    }
  }
}
```

Note: `OTEL_EXPORTER_OTLP_ENDPOINT` is a **relative** path (`/app/_otlp`). The client resolves
it against `HostEnvironment.BaseAddress` so telemetry is sent to the same origin the user
navigated to (the gateway's `/app/_otlp/` proxy), which forwards it to the Aspire dashboard.
This avoids cross-origin issues. The dashboard OTLP API-key header is **not** sent to the
browser; the gateway injects it server-side when forwarding.

### Step 3: JavaScript Initializer Injects Environment Variables

The **ClientServiceDefaults** library includes a [JavaScript initializer](https://learn.microsoft.com/aspnet/core/blazor/fundamentals/startup#javascript-initializers) that runs when the .NET runtime config is loaded:

```javascript
export async function onRuntimeConfigLoaded(config) {
    const configUrl = new URL('_blazor/_configuration', document.baseURI).href;
    const response = await fetch(configUrl);
    if (response.ok) {
        const serverConfig = await response.json();
        const envVars = serverConfig?.webAssembly?.environment;
        if (envVars && Object.keys(envVars).length > 0) {
            config.environmentVariables ??= {};
            for (const [key, value] of Object.entries(envVars)) {
                config.environmentVariables[key] = value;
            }
        }
    }
}
```

This makes configuration available via `Environment.GetEnvironmentVariable()` in the WASM client.

### Step 4: WASM Client Reads the Configuration

In .NET 11, `WebAssemblyHostBuilder.CreateDefault` adds environment variables to `IConfiguration`, so service discovery sees the gateway-provided endpoints (`services__apiservice__https__0` → `services:apiservice:https:0`) without any extra setup:

```csharp
var builder = WebAssemblyHostBuilder.CreateDefault(args);

// Add Aspire client service defaults (OpenTelemetry, service discovery, resilience)
builder.AddBlazorClientServiceDefaults();

// Named HttpClient using service discovery
builder.Services.AddHttpClient("apiservice", client =>
{
    client.BaseAddress = new Uri("https+http://apiservice");
});
```

### Step 5: Telemetry Flows to Aspire Dashboard

The **ClientServiceDefaults** package configures OpenTelemetry to send logs and traces to the OTLP endpoint (which points to the gateway's `/_otlp/` proxy). The gateway forwards this traffic to the Aspire dashboard.

```mermaid
sequenceDiagram
    participant WASM as Blazor WASM
    participant GW as Gateway (YARP)
    participant DB as Aspire Dashboard

    WASM->>GW: POST /app/_otlp/v1/traces (protobuf)
    GW->>DB: Forward to OTLP HTTP endpoint
    DB-->>GW: 200 OK
    GW-->>WASM: 200 OK

    WASM->>GW: POST /app/_otlp/v1/logs (protobuf)
    GW->>DB: Forward to OTLP HTTP endpoint
    DB-->>GW: 200 OK
    GW-->>WASM: 200 OK
```

**Note:** As of .NET 11 ([dotnet/aspnetcore#63814](https://github.com/dotnet/aspnetcore/pull/63814)), `WebAssemblyHost` runs `IHostedService` implementations on startup. OpenTelemetry's `TelemetryHostedService` therefore initializes the tracer and meter providers automatically — no manual `GetService<MeterProvider>()` / `GetService<TracerProvider>()` call is required:

```csharp
await builder.Build().RunAsync();
```

> On .NET 10 (e.g. the Aspire `playground/BlazorStandalone` sample) WASM does **not** run hosted services, so those samples still force provider initialization manually.

## Project Structure

```text
BlazorStandalone/
├── BlazorStandalone.AppHost/                # Aspire orchestrator (net11.0)
│   ├── AppHost.cs                               # AddBlazorWasmApp + AddDotnetProjectBlazorGateway
│   └── Properties/launchSettings.json           # Dashboard gRPC + HTTP OTLP endpoints
│
├── BlazorStandalone/                        # Standalone Blazor WASM client (net11.0)
│   ├── Program.cs                               # AddBlazorClientServiceDefaults() + service discovery
│   └── Pages/Weather.razor                      # Calls apiservice via IHttpClientFactory
│
├── BlazorStandalone.ClientServiceDefaults/  # WASM-side telemetry + config (net11.0)
│   │                                            # Generated by `dotnet new blazorwasm-servicedefaults`
│   │                                            # (.NET 11 template).
│   ├── Extensions.cs                            # AddBlazorClientServiceDefaults()
│   └── wwwroot/*.lib.module.js                  # JS initializer: fetches /_blazor/_configuration
│
├── BlazorStandalone.ServiceDefaults/        # Server-side Aspire defaults (net11.0)
│   └── Extensions.cs                            # Standard AddServiceDefaults()
│
└── BlazorStandalone.ApiService/             # Sample API (net11.0)
    └── Program.cs                              # Minimal API with /weatherforecast
```

## Running the Sample

1. **Start the AppHost:**
   ```bash
   aspire start
   ```

2. **Open the Aspire Dashboard** using the login URL from the console output. Run `aspire wait gateway` before navigating to the app.

3. **Navigate to the WASM app** — click the gateway URL in the Resources page, then append `/app/`

4. **Click "Weather"** to trigger an API call through the YARP proxy

5. **View telemetry** in the Aspire dashboard:
   - **Structured Logs** — logs from `gateway` (server) and `app` (WASM client)
   - **Traces** — distributed traces: `app` → `gateway` → `apiservice`
   - **Metrics** — client metrics export every **5s** (set via
     `PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds` in
     `ClientServiceDefaults/Extensions.cs`) so they appear quickly during a live demo, rather than
     the OpenTelemetry SDK default of 60s.

Stop the app with `aspire stop` when finished.

## Versions & integration notes

This sample uses **Aspire 17.0** with a **.NET 11** Blazor WebAssembly client. All projects target `net11.0`, and all packages come from nuget.org.

Following the Aspire 17 templates, the AppHost is a regular `Microsoft.NET.Sdk` project that references `Aspire.Hosting.AppHost` and `Aspire.Hosting.Dotnet`, and it references other projects by path instead of with `ProjectReference` items. The Blazor hosting integration is still preview-labeled, so its package reference keeps the published preview suffix.

| Package | Version | Source |
|---------|---------|--------|
| `Aspire.Hosting.AppHost` / `Aspire.Hosting.Dotnet` | `17.0.0` | nuget.org |
| `Aspire.Hosting.Blazor` | `17.0.0-preview.1.26567.5` | nuget.org |
| `Microsoft.AspNetCore.Components.WebAssembly` | `11.0.0` | nuget.org |
| Client `OpenTelemetry.*` | `1.19.1` (exporter/hosting), `1.19.0` (instrumentation) | nuget.org |

The **ClientServiceDefaults** project matches the `dotnet new blazorwasm-servicedefaults` template in the .NET 11 SDK, with one intentional behavior difference: a 5s metric export interval instead of the SDK default of 60s so client metrics appear on the dashboard while on stage.

### Remaining workaround

**AppHost `launchSettings.json` adds `ASPIRE_DASHBOARD_OTLP_HTTP_ENDPOINT_URL`.** The `aspire-starter` template only emits the gRPC OTLP endpoint, but WASM clients export via HTTP/protobuf, so the gateway needs the dashboard's **HTTP** OTLP endpoint to proxy client telemetry. _Still required on Aspire 17.0_ — verified by removing it and re-running: `/_blazor/_configuration` drops `OTEL_SERVICE_NAME`, `OTEL_EXPORTER_OTLP_ENDPOINT` and `OTEL_EXPORTER_OTLP_PROTOCOL` entirely, leaving only the service-discovery URLs, so the client emits no telemetry at all. _Tracking:_ [dotnet/aspnetcore#64574](https://github.com/dotnet/aspnetcore/issues/64574), [microsoft/aspire#15691](https://github.com/microsoft/aspire/pull/15691) / [#17384](https://github.com/microsoft/aspire/pull/17384).

### Workarounds dropped after re-verification

Each of these was removed after verifying the app end-to-end on .NET 11 and Aspire 17.0: the Weather page loads 5 forecast rows through service discovery with no console errors, all three OTLP endpoints (`v1/logs`, `v1/traces`, `v1/metrics`) return 200, and the dashboard shows the correlated `app` → `gateway` → `apiservice` trace.

- **Gateway self-export over gRPC instead of HTTP/protobuf.** Earlier versions of the generated `Gateway.cs` crashed at startup with a circular `ILoggerFactory` dependency when the gateway exported its own telemetry over HTTP/protobuf ([microsoft/aspire#18272](https://github.com/microsoft/aspire/issues/18272), [dotnet/aspnetcore#67032](https://github.com/dotnet/aspnetcore/issues/67032)). With Aspire 17.0 the gateway uses `.WithOtlpExporter(OtlpProtocol.HttpProtobuf)`, matching the official playground, and starts healthy.
- **Explicit WASM diagnostics feature switches** (`MetricsSupport`, `EventSourceSupport`, `HttpActivityPropagationSupport`). The .NET 11 SDK enables these by default for Blazor WebAssembly apps ([dotnet/sdk#54824](https://github.com/dotnet/sdk/pull/54824), [#55447](https://github.com/dotnet/sdk/pull/55447)), as confirmed in the generated `runtimeconfig.json`.
- **`builder.Configuration.AddEnvironmentVariables()` and the `Microsoft.Extensions.Configuration.EnvironmentVariables` package reference.** `WebAssemblyHostBuilder.CreateDefault` now adds environment variables to `IConfiguration`, so service discovery resolves the gateway-provided endpoints without a manual bridge.
- **The explicit `Microsoft.OpenApi` package reference in the API service.** `Microsoft.AspNetCore.OpenApi` 11.0.0 brings a newer compatible version transitively, matching the `webapi` template.
- **Explicit `v1/logs` / `v1/traces` / `v1/metrics` endpoints, the `NullLogger` shim, and `BackgroundExportHandler`.** These earlier client workarounds are covered by the `blazorwasm-servicedefaults` template and the current OpenTelemetry packages.
References:
- Official sample: [`microsoft/aspire` · `playground/BlazorStandalone`](https://github.com/microsoft/aspire/tree/main/playground/BlazorStandalone)
- WASM service defaults template epic: [`dotnet/aspnetcore#64574`](https://github.com/dotnet/aspnetcore/issues/64574)
- Gateway/config rework: [`microsoft/aspire#17384`](https://github.com/microsoft/aspire/pull/17384)
- Template/gateway alignment (post-Preview-5): [`dotnet/aspnetcore#67048`](https://github.com/dotnet/aspnetcore/pull/67048)
- ILoggerFactory `CircularDependencyException` (client + gateway): [`dotnet/aspnetcore#67032`](https://github.com/dotnet/aspnetcore/issues/67032)
- Hosted services in `WebAssemblyHost`: [`dotnet/aspnetcore#63814`](https://github.com/dotnet/aspnetcore/pull/63814)
- Root OpenTelemetry-in-WASM issue: [`open-telemetry/opentelemetry-dotnet#2816`](https://github.com/open-telemetry/opentelemetry-dotnet/issues/2816)
- Browser OTLP deadlock workaround: [`open-telemetry/opentelemetry-dotnet#7709`](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7709)
- Enable WASM metrics/EventSource support by default: [`dotnet/aspnetcore#64575`](https://github.com/dotnet/aspnetcore/issues/64575)

Conversely, **.NET 11 removes** one workaround that earlier samples needed: `WebAssemblyHost`
now runs `IHostedService` ([dotnet/aspnetcore#63814](https://github.com/dotnet/aspnetcore/pull/63814)),
so OpenTelemetry's providers start automatically and there's no manual `GetService<MeterProvider>()`
/ `GetService<TracerProvider>()` call. The .NET 10 playground sample still carries that workaround.

## Key Differences from Hosted Blazor

| Aspect | Hosted Blazor | Standalone with Gateway |
|--------|---------------|------------------------|
| **Server** | Blazor Server hosts WASM | Auto-generated Gateway hosts WASM |
| **Config delivery** | DOM comment in rendered HTML | `/_blazor/_configuration` endpoint |
| **JS initializer** | `beforeWebAssemblyStart` | `onRuntimeConfigLoaded` |
| **Telemetry proxy** | Through server's `/_otlp/*` route | Through gateway's `/_otlp/*` route |
| **Service discovery** | Works out of the box | Works out of the box (.NET 11 adds environment variables to `IConfiguration`) |
| **Client discriminator** | `(client)` suffix on service name | Separate resource name (e.g., `app`) |
| **CORS** | Not needed (same origin) | Not needed (gateway is same origin) |
