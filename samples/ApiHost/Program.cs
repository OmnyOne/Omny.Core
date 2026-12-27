using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Omny.Core.AspNet;
using Omny.Core.Events;
using Omny.Core.Sql.Dapper;
using Omny.Core.Tenancy;
using Omny.Sample.Api;

var builder = WebApplication.CreateSlimBuilder(args);
var config = builder.Configuration;
var deploymentTenants = JsonSerializer.Deserialize(config["OMNY_TENANTS_JSON"] ?? "{}", HostJson.Default.DictionaryStringTenantSettings)
    ?? throw new InvalidOperationException("OMNY_TENANTS_JSON must be an object keyed by domain.");
var domains = config.GetSection("Omny:Domains").GetChildren()
    .Where(domain => domain.Value is not null)
    .Select(domain => KeyValuePair.Create(domain.Key, new Tenant(domain.Value!)))
    .Concat(deploymentTenants.Select(entry => KeyValuePair.Create(entry.Key, new Tenant(entry.Value.Id))))
    .ToArray();
ITenantDirectory tenants = new DomainTenants(domains.Length > 0 ? domains :
    builder.Environment.IsDevelopment()
        ? [KeyValuePair.Create("localhost", new Tenant("sample")), KeyValuePair.Create("127.0.0.1", new Tenant("sample"))]
        : []);

var databases = config.GetOmnyDatabases((tenant, _) =>
    ValueTask.FromResult(config.GetSection("Omny:TenantDatabases")[tenant.Id]));
var sql = new PostgresSql(databases);
IVisitStatements statements = new VisitStatements();
var events = new InProcessEvents();
var visits = new VisitsApi(tenants, sql, statements, events);
VisitsApiOmnyEvents.Map(events, visits);

var app = builder.Build();
if (config["OMNY_ORIGIN_SECRET"] is { Length: > 0 } originSecret)
{
    var expected = Encoding.UTF8.GetBytes(originSecret);
    app.Use(async (context, next) =>
    {
        if (context.Request.Path == "/_omny/lambda")
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        var headers = context.Request.Headers;
        var credential = Encoding.UTF8.GetBytes(headers["X-Omny-Origin-Secret"].ToString());
        var domain = headers["X-Omny-Tenant-Domain"].ToString();
        if (!CryptographicOperations.FixedTimeEquals(credential, expected)
            || Uri.CheckHostName(domain) != UriHostNameType.Dns)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        context.Request.Host = new HostString(domain);
        await next(context);
    });
}
var endpoints = app.MapOmnyApis(tenants.UseTenantOidc(new ConfiguredOidc(config, deploymentTenants.Values)));
StatusApiOmnyEndpoints.Map(endpoints);
VisitsApiOmnyEndpoints.Map(endpoints, visits);

app.MapGet("/health/ready", (RequestDelegate)(async context =>
{
    try
    {
        if (!await sql.HasMigrationAsync("001_visits.sql", context.RequestAborted))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        await sql.CheckAsync("SELECT 1 FROM visits WHERE 1 = 0", context.RequestAborted);
        context.Response.StatusCode = StatusCodes.Status200OK;
    }
    catch (Exception exception) when (exception is Npgsql.NpgsqlException or TimeoutException)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
    }
}));

await app.RunAsync();

internal sealed record TenantSettings(string Id, string? Issuer, string? Audience);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Dictionary<string, TenantSettings>))]
internal partial class HostJson : JsonSerializerContext;

internal sealed class ConfiguredOidc(IConfiguration configuration, IEnumerable<TenantSettings> deploymentTenants)
    : ITenantOidcProvider
{
    public ValueTask<TenantOidc?> FindAsync(Tenant tenant, CancellationToken cancellationToken)
    {
        var section = configuration.GetSection("Omny:Oidc").GetSection(tenant.Id);
        var deployment = deploymentTenants.FirstOrDefault(candidate => candidate.Id == tenant.Id);
        return ValueTask.FromResult(Uri.TryCreate(section["Issuer"] ?? deployment?.Issuer, UriKind.Absolute, out var issuer)
            && (section["Audience"] ?? deployment?.Audience) is { Length: > 0 } audience
                ? new TenantOidc(issuer, audience)
                : null);
    }
}
