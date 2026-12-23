using System.Text.Json.Serialization;
using Microsoft.AspNetCore.StaticFiles;

var builder = WebApplication.CreateBuilder(args);
ConfigureListeningPort(builder);

var app = builder.Build();

// The image is environment-agnostic: runtime settings are served to the browser as /config.json.
var clientConfig = new ClientConfig(
    BffBaseUrl: (Environment.GetEnvironmentVariable("BFF_BASE_URL") ?? string.Empty).Trim().TrimEnd('/'),
    FeVersion: EnvOrDefault("FE_VERSION", "dev"),
    Revision: EnvOrDefault("CONTAINER_APP_REVISION", "local"),
    ConversationIdPrefix: EnvOrDefault("CONVERSATION_ID_PREFIX", "c-"));

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = SetCacheHeaders });

app.MapGet("/config.json", (HttpContext http) =>
{
    http.Response.Headers.CacheControl = "no-cache";
    return Results.Json(clientConfig);
});
app.MapGet("/health", () => Results.Text("ok"));
app.MapGet("/ready", () => Results.Text("ready"));

app.Run();

static string EnvOrDefault(string name, string fallback)
{
    var value = Environment.GetEnvironmentVariable(name);
    return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
}

static void ConfigureListeningPort(WebApplicationBuilder builder)
{
    var port = Environment.GetEnvironmentVariable("PORT");
    if (!string.IsNullOrWhiteSpace(port))
    {
        builder.WebHost.UseUrls($"http://+:{port.Trim()}");
        return;
    }

    // Respect ASPNETCORE_URLS / ASPNETCORE_HTTP_PORTS / --urls; fall back to 8080 only when nothing is configured.
    var configured = builder.Configuration["URLS"]
        ?? builder.Configuration["HTTP_PORTS"]
        ?? builder.Configuration["HTTPS_PORTS"];
    if (string.IsNullOrWhiteSpace(configured))
    {
        builder.WebHost.UseUrls("http://+:8080");
    }
}

static void SetCacheHeaders(StaticFileResponseContext context)
{
    var name = context.File.Name;
    var revalidate = name.Equals("index.html", StringComparison.OrdinalIgnoreCase)
        || name.Equals("config.json", StringComparison.OrdinalIgnoreCase);
    context.Context.Response.Headers.CacheControl = revalidate ? "no-cache" : "public,max-age=300";
}

internal sealed record ClientConfig(
    [property: JsonPropertyName("bffBaseUrl")] string BffBaseUrl,
    [property: JsonPropertyName("feVersion")] string FeVersion,
    [property: JsonPropertyName("revision")] string Revision,
    [property: JsonPropertyName("conversationIdPrefix")] string ConversationIdPrefix);
