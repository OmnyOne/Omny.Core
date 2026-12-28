using Omny.Core.Events.Sql;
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
using Omny.Core.Web;
using Omny.Sample.Api;

using Omny.Core.Telemetry;

var builder = WebApplication.CreateSlimBuilder(args);
builder.Services.AddOmnyTracing("omny-api");
if (builder.Environment.IsDevelopment())
    builder.Services.AddOpenApi(options => options.AddOperationTransformer<OmnyOpenApiParameters>());
var config = builder.Configuration;
var deploymentTenants = JsonSerializer.Deserialize(config["OMNY_TENANTS_JSON"] ?? "{}", HostJson.Default.DictionaryStringTenantSettings)
    ?? throw new InvalidOperationException("OMNY_TENANTS_JSON must be an object keyed by domain.");
var cloudDatabases = JsonSerializer.Deserialize(config["OMNY_TENANT_DATABASES_JSON"] ?? "{}",
    HostJson.Default.DictionaryStringString) ?? new();
var databases = config.GetOmnyDatabases((tenant, _) =>
    ValueTask.FromResult(cloudDatabases.GetValueOrDefault(tenant.Id) ?? config.GetSection("Omny:TenantDatabases")[tenant.Id]));
var sql = new PostgresSql(databases);
var controlSql = new PostgresSql(new TenantDatabases(databases.Primary));
var tenantStore = new PostgresTenantConfiguration(controlSql);
var testIssuer = builder.Environment.IsDevelopment() ? config["OMNY_TEST_OIDC_ISSUER"] : null;
var tenants = new TenantDirectory(SampleTenantPlugin.Create(deploymentTenants, builder.Environment.IsDevelopment(), testIssuer), tenantStore);
var access = new TenantAccess(TenantFeatures.Permissions(), SampleTenantPlugin.Roles(testIssuer), tenantStore, tenantStore);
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

var testOidc = testIssuer is not null;
var oidc = new ConfiguredOidc(config, deploymentTenants.Values, testOidc);
var sessions = new BrowserSessionEndpoints(tenants, oidc, new BrowserSessions(new PostgresBrowserSessions(controlSql)),
    tenants.AuthenticateTenantIdentity(oidc, testOidc), builder.Environment.IsDevelopment());
var app = builder.Build();
if (app.Environment.IsDevelopment())
    app.MapOpenApi("/api/openapi/{documentName}.json");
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
sessions.UseCsrfProtection(app);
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
if (testOidc)
    app.MapGet("/auth/test-callback", (RequestDelegate)(context => context.Response.WriteAsync("Test sign-in complete.")));
sessions.Map(app);
var endpoints = app.MapOmnyApis(authenticateTenant: sessions.AuthenticateAsync);
StatusApiOmnyEndpoints.Map(endpoints);
VisitsApiOmnyEndpoints.Map(endpoints, visits);
Scheduling.Map(endpoints, tenants, controlSql);
TenantProfileApiOmnyEndpoints.Map(endpoints, new TenantProfileApi(tenants, TenantFeatures.Frontend()));
endpoints.MapTenantPermission(tenants, access, "/api/access/courts", Omny.Core.Web.HttpMethod.Get, "courts.manage", AccessGranted);
endpoints.MapTenantPermission(tenants, access, "/api/access/season", Omny.Core.Web.HttpMethod.Get, "season.configure", AccessGranted);

static ValueTask<ApiResponse> AccessGranted(ApiRequest request, CancellationToken token) =>
    ValueTask.FromResult(new ApiResponse(204, "") { CacheControl = "no-store" });

app.MapGet("/health/ready", (RequestDelegate)(async context =>
{
    try
    {
        if (!await sql.HasMigrationAsync("006_session_cleanup.sql", context.RequestAborted))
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

internal sealed record TenantSettings(string Id, string? Issuer, string? Audience, string? Type, string? Subtype,
    string? TimeZone, string? OwnerIssuer, string? OwnerSubject);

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
        if (testOidc && (tenant.Id is "sample" or "sample-alternate" or "all-year")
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
