var builder = DistributedApplication.CreateBuilder(args);

var apiService = builder.AddDotnetProject("apiservice", "../BlazorStandalone.ApiService/BlazorStandalone.ApiService.csproj")
    .WithHttpHealthCheck("/health");

// Register the standalone Blazor WebAssembly app as a resource.
// The resource name becomes the URL path prefix (e.g., "app" -> served at /app/).
var blazorApp = builder.AddBlazorWasmApp("app", "../BlazorStandalone/BlazorStandalone.csproj")
    .WithReference(apiService);

// The Blazor Gateway serves the WASM static files and proxies API/OTLP traffic.
builder.AddDotnetProjectBlazorGateway("gateway")
    .WithExternalHttpEndpoints()
    .WithOtlpExporter(OtlpProtocol.HttpProtobuf)
    .WithBlazorClientApp(blazorApp);

builder.Build().Run();