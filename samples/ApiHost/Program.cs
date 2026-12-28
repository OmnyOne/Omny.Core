using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.SQS;
using Omny.Core.AspNet;
using Omny.Core.Events.Postgres;
using Omny.Core.Events.Sqs;
using Omny.Core.Sql.Dapper;
using Omny.Core.Tenancy;
using Omny.Sample.Api;

using Omny.Core.Telemetry;

var builder = WebApplication.CreateSlimBuilder(args);
builder.Services.AddOmnyTracing("omny-api");
var config = builder.Configuration;
var deploymentTenants = JsonSerializer.Deserialize(config["OMNY_TENANTS_JSON"] ?? "{}", HostJson.Default.DictionaryStringTenantSettings)
    ?? throw new InvalidOperationException("OMNY_TENANTS_JSON must be an object keyed by domain.");
var domains = config.GetSection("Omny:Domains").GetChildren()
    .Where(domain => domain.Value is not null)
    .Select(domain => KeyValuePair.Create(domain.Key, Profile(domain.Value!)))
    .Concat(deploymentTenants.Select(entry => KeyValuePair.Create(entry.Key, Profile(entry.Value.Id, entry.Value))))
    .ToArray();
ITenantDirectory tenants = new DomainTenants(domains.Length > 0 ? domains :
    builder.Environment.IsDevelopment()
        ? [KeyValuePair.Create("localhost", Profile("sample")), KeyValuePair.Create("127.0.0.1", Profile("sample"))]
        : []);

Tenant Profile(string id, TenantSettings? deployment = null)
{
    var profile = config.GetSection("Omny:TenantProfiles").GetSection(id);
    return new(id)
    {
        Type = profile["Type"] ?? deployment?.Type,
        Subtype = profile["Subtype"] ?? deployment?.Subtype
    };
}

var cloudDatabases = JsonSerializer.Deserialize(config["OMNY_TENANT_DATABASES_JSON"] ?? "{}",
    HostJson.Default.DictionaryStringString) ?? new();
var databases = config.GetOmnyDatabases((tenant, _) =>
    ValueTask.FromResult(cloudDatabases.GetValueOrDefault(tenant.Id) ?? config.GetSection("Omny:TenantDatabases")[tenant.Id]));
var sql = new PostgresSql(databases);
IVisitStatements statements = new VisitStatements();
var events = new PostgresEvents(sql);
var visits = new VisitsApi(tenants, sql, statements, new PostgresVisitWriter(events, statements));
var aws = !string.IsNullOrEmpty(config["AWS_LAMBDA_FUNCTION_NAME"]);
using var sqs = config["OMNY_SQS_DEFAULT_QUEUE"] is not null ? new AmazonSQSClient() : null;
if (aws && sqs is null)
    throw new InvalidOperationException("Configure SQS for the Lambda outbox.");
using var localQueue = !aws && config["OMNY_SQS_LOCAL_QUEUE_NAME"] is { Length: > 0 } queueName
    ? new FlociOutboxQueue(config, queueName, events, statements)
    : null;
IEventTransport transport = localQueue is not null ? localQueue
    : sqs is not null ? SqsEvents.FromEnvironment(sqs)
    : new LocalEvents(events, statements);
if (!aws)
{
    builder.Services.AddSingleton<IHostedService>(services => new LocalOutboxPump(events, transport,
        [new Tenant(""), .. config.GetSection("Omny:TenantDatabases").GetChildren().Select(item => new Tenant(item.Key))],
        localQueue, services.GetRequiredService<ILogger<LocalOutboxPump>>()));
}

var app = builder.Build();
app.UseOmnyRequestIdentity(aws);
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
app.Use(async (context, next) =>
{
    var requestFailed = false;
    try
    {
        await next(context);
    }
    catch
    {
        requestFailed = true;
        throw;
    }
    finally
    {
        if (aws && !context.Request.Path.StartsWithSegments("/health")
            && context.Features.Get<OmnyRequestIdentity>() is { } identity)
        {
            var reason = requestFailed || context.Response.StatusCode >= 500 ? "http_5xx" : null;
            if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    var tenant = await tenants.FindAsync(context.Request.Host.Host, deadline.Token);
                    if (tenant is not null)
                    {
                        var result = await events.FlushAsync(tenant, transport, identity.EventSourceId,
                            cancellationToken: deadline.Token);
                        if (result.State != OutboxFlushState.Drained)
                            reason = result.State == OutboxFlushState.SendFailed ? "send_failed" : "pending";
                    }
                }
                catch (Exception error)
                {
                    reason = "flush_interrupted";
                    app.Logger.LogWarning("Outbox flush interrupted for {SourceId}: {ErrorType}",
                        identity.EventSourceId, error.GetType().Name);
                }
            }

            if (reason is not null)
                app.Logger.LogWarning("{OutboxRecoverySignal}", LambdaOutboxRecovery.Message(identity.EventSourceId, reason));
        }
    }
});
var testOidc = builder.Environment.IsDevelopment() && config["OMNY_TEST_OIDC_ISSUER"] is not null;
if (testOidc)
    app.MapGet("/auth/test-callback", (RequestDelegate)(context => context.Response.WriteAsync("Test sign-in complete.")));
var endpoints = app.MapOmnyApis(authenticate:
    tenants.AuthenticateTenantOidc(new ConfiguredOidc(config, deploymentTenants.Values, testOidc), testOidc));
StatusApiOmnyEndpoints.Map(endpoints);
VisitsApiOmnyEndpoints.Map(endpoints, visits);
Scheduling.Map(endpoints, tenants, new PostgresSql(new TenantDatabases(databases.Primary)));

app.MapGet("/health/ready", (RequestDelegate)(async context =>
{
    try
    {
        if (!await sql.HasMigrationAsync("003_scheduling.sql", context.RequestAborted))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        await sql.CheckAsync("SELECT 1 FROM visits WHERE 1 = 0", context.RequestAborted);
        context.Response.StatusCode = localQueue is null || await localQueue.IsHealthyAsync(context.RequestAborted)
            ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable;
    }
    catch (Exception exception) when (exception is Npgsql.NpgsqlException or Amazon.Runtime.AmazonServiceException or HttpRequestException or TimeoutException)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
    }
}));

await app.RunAsync();

internal sealed record TenantSettings(string Id, string? Issuer, string? Audience, string? Type, string? Subtype);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Dictionary<string, TenantSettings>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class HostJson : JsonSerializerContext;

internal sealed class ConfiguredOidc(IConfiguration configuration, IEnumerable<TenantSettings> deploymentTenants,
    bool testOidc)
    : ITenantOidcProvider
{
    public ValueTask<TenantOidc?> FindAsync(Tenant tenant, CancellationToken cancellationToken)
    {
        if (testOidc && (tenant.Id is "sample" or "sample-alternate")
            && Uri.TryCreate(configuration["OMNY_TEST_OIDC_ISSUER"], UriKind.Absolute, out var local))
            return ValueTask.FromResult<TenantOidc?>(new(local, "omny-api"));
        var section = configuration.GetSection("Omny:Oidc").GetSection(tenant.Id);
        var deployment = deploymentTenants.FirstOrDefault(candidate => candidate.Id == tenant.Id);
        return ValueTask.FromResult(Uri.TryCreate(section["Issuer"] ?? deployment?.Issuer, UriKind.Absolute, out var issuer)
            && (section["Audience"] ?? deployment?.Audience) is { Length: > 0 } audience
                ? new TenantOidc(issuer, audience)
                : null);
    }
}
