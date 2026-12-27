using Yarp.ReverseProxy.Configuration;

using Omny.Core.Telemetry;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddOmnyTracing("omny-gateway");
var origins = builder.Configuration.GetSection("Omny:Origins").GetChildren()
    .Select(section => new Origin(Value(section, "Name"), Value(section, "Url"), Value(section, "HealthPath")))
    .ToArray();
var routes = builder.Configuration.GetSection("Omny:Routes").GetChildren()
    .Select((section, index) =>
    {
        var pattern = Value(section, "Pattern");
        return new RouteConfig
        {
            RouteId = $"route-{index}",
            ClusterId = Value(section, "Origin"),
            Order = index,
            Match = new RouteMatch
            {
                Path = pattern == "/**" ? "/{**remaining}" :
                    pattern.EndsWith("/*", StringComparison.Ordinal) ? pattern[..^1] + "{**remaining}" : pattern
            },
            Transforms = [new Dictionary<string, string> { ["RequestHeaderOriginalHost"] = "true" }]
        };
    }).ToArray();
var clusters = origins.Select(origin => new ClusterConfig
{
    ClusterId = origin.Name,
    Destinations = new Dictionary<string, DestinationConfig>
    {
        ["app"] = new() { Address = origin.Url }
    }
}).ToArray();
if (origins.Length == 0 || routes.Length == 0)
    throw new InvalidOperationException("Missing Omny gateway configuration.");
builder.Services.AddReverseProxy().LoadFromMemory(routes, clusters);
builder.Services.AddHttpClient("readiness", client => client.Timeout = TimeSpan.FromSeconds(2))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

var app = builder.Build();
app.MapGet("/_omny/ready", async (IHttpClientFactory clients, CancellationToken token) =>
{
    using var client = clients.CreateClient("readiness");
    try
    {
        var health = await Task.WhenAll(origins.Select(async origin =>
        {
            using var response = await client.GetAsync(new Uri(new Uri(origin.Url), origin.HealthPath), token);
            return response.IsSuccessStatusCode;
        }));
        return Results.StatusCode(health.All(ready => ready) ? 204 : 503);
    }
    catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
    {
        return Results.StatusCode(503);
    }
}).WithOrder(int.MinValue);
app.MapReverseProxy();
await app.RunAsync();

static string Value(IConfiguration section, string key) => section[key]
    ?? throw new InvalidOperationException($"Missing gateway configuration {key}.");

internal sealed record Origin(string Name, string Url, string HealthPath);
