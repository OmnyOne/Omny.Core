using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.CognitoIdentityProvider;
using Amazon.Lambda.AspNetCoreServer.Hosting;
using Amazon.DynamoDBv2;
using Amazon.Lambda.Serialization.SystemTextJson;
using Amazon.SQS;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Omny.Core.Caching.DynamoDb;
using Omny.Core.Email;
using Omny.Core.Email.Ses;
using Omny.Core.Events;
using Omny.Core.Events.Lambda;
using Omny.Core.Events.Postgres;
using Omny.Core.Events.Sql;
using Omny.Core.Events.Sqs;
using Omny.Core.Payments;
using Omny.Core.Sql;
using Omny.Core.Sql.Dapper;
using Omny.Core.Telemetry;
using Omny.Core.Tenancy;
using Omny.Core.Tenancy.Cognito;
using Omny.Core.Web;

namespace Omny.Core.AspNet;

public static class OmnyAspNetCore
{
    public static WebApplicationBuilder AddOmnyAspNetCore(this WebApplicationBuilder builder,
        Action<OmnyAspNetCoreOptions>? configure = null)
    {
        var options = new OmnyAspNetCoreOptions(builder.Services);
        configure?.Invoke(options);
        var services = builder.Services;
        var config = builder.Configuration;
        var aws = !string.IsNullOrEmpty(config["AWS_LAMBDA_FUNCTION_NAME"]);
        if (aws)
            services.AddAWSLambdaHosting<OmnyLambdaHttpApiJsonSerializerContext>(LambdaEventSource.HttpApi,
                new SourceGeneratorLambdaJsonSerializer<OmnyLambdaHttpApiJsonSerializerContext>(), _ => { });
        var allowLoopback = builder.Environment.IsDevelopment()
            || bool.TryParse(config["OMNY_OIDC_ALLOW_LOOPBACK_HTTP"], out var configuredLoopback) && configuredLoopback;
        var allowLoopbackTls = bool.TryParse(config["OMNY_OIDC_ALLOW_LOOPBACK_TLS"], out var configuredLoopbackTls)
            && configuredLoopbackTls;
        services.AddSingleton(options);
        var oidcConnectHost = config["OMNY_OIDC_CONNECT_HOST"];
        services.AddHttpClient("omny-oidc").ConfigurePrimaryHttpMessageHandler(() =>
        {
            var handler = new SocketsHttpHandler();
            if (allowLoopbackTls)
                handler.SslOptions.RemoteCertificateValidationCallback = (sender, certificate, _, _) =>
                    certificate is not null && sender is SslStream stream && IsLoopbackHost(stream.TargetHostName);
            if (!string.IsNullOrWhiteSpace(oidcConnectHost))
                handler.ConnectCallback = async (context, cancellationToken) =>
                {
                    var client = new TcpClient();
                    try
                    {
                        await client.ConnectAsync(oidcConnectHost, context.DnsEndPoint.Port, cancellationToken);
                        return client.GetStream();
                    }
                    catch
                    {
                        client.Dispose();
                        throw;
                    }
                };
            return handler;
        });
        services.TryAddSingleton(_ => JsonSerializer.Deserialize(config["OMNY_TENANTS_JSON"] ?? "{}",
            OmnyHostJson.Default.DictionaryStringOmnyTenantSettings)
            ?? throw new InvalidOperationException("OMNY_TENANTS_JSON must be an object keyed by domain."));
        services.AddOmnyTracing(options.ServiceName);
        if (options.EnableOpenApi ?? allowLoopback)
            services.AddOpenApi(settings => settings.AddOperationTransformer<OmnyOpenApiParameters>());

        services.TryAddSingleton(provider =>
        {
            var overrides = JsonSerializer.Deserialize(config["OMNY_TENANT_DATABASES_JSON"] ?? "{}", OmnyHostJson.Default.DictionaryStringString) ?? new();
            return config.GetOmnyDatabases((tenant, _) => ValueTask.FromResult(
                overrides.GetValueOrDefault(tenant.Id) ?? config.GetSection("Omny:TenantDatabases")[tenant.Id]));
        });
        services.TryAddSingleton<PostgresSql>();
        services.TryAddSingleton<ITransactionalSql>(provider => provider.GetRequiredService<PostgresSql>());
        services.TryAddSingleton<ISql>(provider => provider.GetRequiredService<ITransactionalSql>());
        services.TryAddSingleton(provider => new OmnyConfigurationDatabase(new PostgresSql(
            new TenantDatabases(config["OMNY_PLATFORM_DATABASE"] is { Length: > 0 } platform
                ? platform : provider.GetRequiredService<TenantDatabases>().Primary))));
        services.TryAddSingleton(provider => new PostgresTenantConfiguration(provider.GetRequiredService<OmnyConfigurationDatabase>().Sql));
        services.TryAddSingleton<ITenantDefinitions>(provider =>
        {
            var entries = provider.GetRequiredService<Dictionary<string, OmnyTenantSettings>>();
            var profiles = entries.Values.Select(entry => new Tenant(entry.Id)
            {
                Type = entry.Type, Subtype = entry.Subtype, TimeZone = entry.TimeZone
            }).Distinct();
            var domains = entries.Select(entry =>
            {
                var ownerIssuer = entry.Value.OwnerIssuer ?? entry.Value.Issuer;
                if (string.IsNullOrWhiteSpace(ownerIssuer) || string.IsNullOrWhiteSpace(entry.Value.OwnerSubject))
                    throw new InvalidOperationException($"Configure an owner issuer and subject for {entry.Key}.");
                return new TenantDomain(entry.Key, entry.Value.Id, new(ownerIssuer, entry.Value.OwnerSubject));
            });
            return new TenantDefinitions(profiles, domains);
        });
        if (config["OMNY_CACHE_TABLE"] is { Length: > 0 } cacheTable)
        {
            var emulator = config["OMNY_DYNAMODB_ENDPOINT"];
            services.TryAddSingleton<IAmazonDynamoDB>(_ =>
            {
                // A slow cache must not be slower than the database it stands in for.
                var settings = new AmazonDynamoDBConfig { Timeout = TimeSpan.FromSeconds(1), MaxErrorRetry = 1 };
                if (!string.IsNullOrEmpty(emulator)) settings.ServiceURL = emulator;
                return new AmazonDynamoDBClient(settings);
            });
            services.TryAddSingleton<ITenantCacheStore>(provider => new DynamoDbTenantCacheStore(
                provider.GetRequiredService<IAmazonDynamoDB>(), cacheTable,
                provider.GetRequiredService<ILogger<DynamoDbTenantCacheStore>>()));
            if (!aws && !string.IsNullOrEmpty(emulator))
                services.AddHostedService(provider => new LocalCacheTable(
                    provider.GetRequiredService<IAmazonDynamoDB>(), cacheTable));
        }
        services.TryAddSingleton(provider => new TenantCache(provider.GetService<ITenantCacheStore>()));
        // Applications that keep roles in the database can register this for the role interfaces.
        services.TryAddSingleton(provider =>
        {
            var store = provider.GetRequiredService<PostgresTenantConfiguration>();
            return new CachedTenantRoles(store, store, store, store, provider.GetRequiredService<TenantCache>());
        });
        services.TryAddSingleton(provider => new TenantDirectory(provider.GetRequiredService<ITenantDefinitions>(),
            new CachedTenantDefinitions(provider.GetRequiredService<PostgresTenantConfiguration>(),
                provider.GetRequiredService<TenantCache>())));
        services.TryAddSingleton<ITenantDirectory>(provider => provider.GetRequiredService<TenantDirectory>());
        services.TryAddSingleton<ITenantOidcProvider, ConfiguredTenantOidc>();
        services.TryAddSingleton<IBrowserSessionStore>(provider => new PostgresBrowserSessions(provider.GetRequiredService<OmnyConfigurationDatabase>().Sql));
        services.TryAddSingleton<BrowserSessions>();
        services.TryAddSingleton(provider => new BrowserOidcEndpoints(tenants: provider.GetRequiredService<ITenantDirectory>(),
            oidc: provider.GetRequiredService<ITenantOidcProvider>(), sessions: provider.GetRequiredService<BrowserSessions>(),
            authenticateBearer: provider.GetRequiredService<ITenantDirectory>().AuthenticateTenantIdentity(
                provider.GetRequiredService<ITenantOidcProvider>(), allowLoopback,
                provider.GetRequiredService<IHttpClientFactory>().CreateClient("omny-oidc")),
            clients: provider.GetRequiredService<IHttpClientFactory>(), allowLoopbackHttp: allowLoopback,
            requireVerifiedEmail: options.RequireVerifiedEmail,
            verifiedEmails: options.RecordVerifiedEmails ? provider.GetRequiredService<IVerifiedEmails>() : null));
        services.TryAddSingleton<IVerifiedEmails>(provider =>
            new PostgresVerifiedEmails(provider.GetRequiredService<OmnyConfigurationDatabase>().Sql));
        services.TryAddSingleton<IPaymentProvider>(_ => PaymentProviders.Create(name => config[name],
            new HttpClient { Timeout = TimeSpan.FromSeconds(10) }));
        services.TryAddSingleton(provider =>
        {
            var tenants = provider.GetRequiredService<ITenantDirectory>();
            var oidc = provider.GetRequiredService<ITenantOidcProvider>();
            return new BrowserSessionEndpoints(tenants, oidc, provider.GetRequiredService<BrowserSessions>(),
                tenants.AuthenticateTenantIdentity(oidc, allowLoopback),
                provider.GetRequiredService<BrowserOidcEndpoints>(), allowLoopback);
        });
        services.TryAddSingleton<IEmailSender>(_ => config[SesEmailSender.FromVariable] is { Length: > 0 } from
            ? SesEmailSender.Create(from, config[SesEmailSender.RegionVariable],
                config[SesEmailSender.ConfigurationSetVariable])
            : aws ? new UnconfiguredEmailSender() : new CapturedEmailSender());
        services.TryAddSingleton<ISignInAccounts>(provider => config[CognitoSignInAccounts.UserPoolVariable] is { Length: > 0 } pool
            ? new CognitoSignInAccounts(new AmazonCognitoIdentityProviderClient(), pool, provider.GetRequiredService<ITenantOidcProvider>())
            : new UnmanagedSignInAccounts());
        services.TryAddSingleton<PostgresEvents>();
        services.TryAddSingleton<OmnyEventHandlers>(_ => (_, _) =>
            throw new InvalidOperationException("Register OmnyEventHandlers to consume local events."));
        if (config["OMNY_SQS_DEFAULT_QUEUE"] is not null)
            services.TryAddSingleton<IAmazonSQS>(_ => new AmazonSQSClient());
        if (!aws && config["OMNY_SQS_LOCAL_QUEUE_NAME"] is { Length: > 0 } queueName)
            services.TryAddSingleton(provider => new LocalSqsOutboxQueue(config, queueName, provider.GetRequiredService<PostgresEvents>(),
                provider, provider.GetRequiredService<OmnyEventHandlers>()));
        services.TryAddSingleton<IEventTransport>(provider =>
        {
            if (provider.GetService<LocalSqsOutboxQueue>() is { } queue)
                return queue;
            if (provider.GetService<IAmazonSQS>() is { } sqs)
                return SqsEvents.FromEnvironment(sqs);
            if (aws)
                throw new InvalidOperationException("Configure SQS for the Lambda outbox.");
            return new LocalEvents(provider.GetRequiredService<PostgresEvents>(), provider,
                provider.GetRequiredService<OmnyEventHandlers>());
        });
        if (!aws)
            services.AddHostedService(provider => new LocalOutboxPump(provider.GetRequiredService<PostgresEvents>(),
                provider.GetRequiredService<IEventTransport>(),
                OutboxDatabases(config, services: provider),
                provider.GetService<LocalSqsOutboxQueue>(), provider.GetRequiredService<ILogger<LocalOutboxPump>>()));
        return builder;
    }

    public static IHttpEndpoints UseOmnyAspNetCore(this WebApplication app)
    {
        var config = app.Configuration;
        var services = app.Services;
        var options = services.GetRequiredService<OmnyAspNetCoreOptions>();
        var aws = !string.IsNullOrEmpty(config["AWS_LAMBDA_FUNCTION_NAME"]);
        var tenants = services.GetRequiredService<ITenantDirectory>();
        var sessions = services.GetRequiredService<BrowserSessionEndpoints>();
        var browserOidc = services.GetRequiredService<BrowserOidcEndpoints>();
        if (options.EnableOpenApi ?? app.Environment.IsDevelopment())
            app.MapOpenApi("/api/openapi/{documentName}.json");
        app.Use(async (context, next) =>
        {
            using var remembered = RequestCache.Begin();
            await next(context);
        });
        app.UseOmnyRequestIdentity(aws);
        if (aws)
            // The Lambda adapter sends a null content type for empty responses, which function URLs may not accept.
            app.Use((context, next) =>
            {
                context.Response.OnStarting(() =>
                {
                    context.Response.ContentType ??= "text/plain; charset=utf-8";
                    return Task.CompletedTask;
                });
                return next(context);
            });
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
        browserOidc.Map(app);
        app.Use(async (context, next) =>
        {
            var failed = false;
            try { await next(context); }
            catch { failed = true; throw; }
            finally
            {
                if (aws && !context.Request.Path.StartsWithSegments("/health")
                    && context.Features.Get<OmnyRequestIdentity>() is { } identity)
                {
                    var reason = failed || context.Response.StatusCode >= 500 ? "http_5xx" : null;
                    if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
                    {
                        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        try
                        {
                            var tenant = await tenants.FindAsync(context.Request.Host.Host, deadline.Token);
                            if (tenant is not null)
                            {
                                var result = await services.GetRequiredService<PostgresEvents>().FlushAsync(tenant,
                                    services.GetRequiredService<IEventTransport>(), identity.EventSourceId, cancellationToken: deadline.Token);
                                if (result.State != OutboxFlushState.Drained)
                                    reason = result.State == OutboxFlushState.SendFailed ? "send_failed" : "pending";
                            }
                        }
                        catch (Exception error)
                        {
                            reason = "flush_interrupted";
                            app.Logger.LogWarning("Outbox flush interrupted for {SourceId}: {ErrorType}", identity.EventSourceId, error.GetType().Name);
                        }
                    }
                    if (reason is not null)
                        app.Logger.LogWarning("{OutboxRecoverySignal}", LambdaOutboxRecovery.Message(identity.EventSourceId, reason));
                }
            }
        });
        sessions.Map(app);
        app.MapGet("/health/ready", (RequestDelegate)(async context =>
        {
            try
            {
                var database = services.GetRequiredService<PostgresSql>();
                if (options.RequiredMigration is { } migration && !await database.HasMigrationAsync(migration, context.RequestAborted))
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    return;
                }
                if (options.RequiredPlatformMigration is { } platformMigration
                    && services.GetRequiredService<OmnyConfigurationDatabase>().Sql is PostgresSql platform
                    && !await platform.HasMigrationAsync(platformMigration, context.RequestAborted))
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    return;
                }
                await database.CheckAsync(options.ReadinessSql ?? "SELECT 1", context.RequestAborted);
                var queue = services.GetService<LocalSqsOutboxQueue>();
                context.Response.StatusCode = queue is null || await queue.IsHealthyAsync(context.RequestAborted) ? 200 : 503;
            }
            catch (Exception exception) when (exception is Npgsql.NpgsqlException or Amazon.Runtime.AmazonServiceException or HttpRequestException or TimeoutException)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            }
        }));
        return app.MapOmnyApis(authenticateTenant: sessions.AuthenticateAsync);
    }

    /// <summary>
    /// Runs the web host. In a Lambda configured with OMNY_EVENT_CONSUMER the same binary consumes
    /// durable events, or recovers the outbox, instead of serving HTTP.
    /// </summary>
    public static async Task RunOmnyAsync(this WebApplication app, CancellationToken cancellationToken = default)
    {
        if (LambdaEvents.ConfiguredConsumer is not { } consumer
            || string.IsNullOrEmpty(app.Configuration["AWS_LAMBDA_FUNCTION_NAME"]))
        {
            await app.RunAsync(cancellationToken);
            return;
        }

        var services = app.Services;
        // The web host starts tracing when it runs, so an event host has to resolve it.
        _ = services.GetService<OpenTelemetry.Trace.TracerProvider>();
        var handlers = services.GetRequiredService<OmnyEventHandlers>();
        await new LambdaEvents(services.GetRequiredService<PostgresEvents>(), services.GetRequiredService<IEventTransport>(),
            OutboxDatabases(app.Configuration, services), session => handlers(services, session), consumer, SesFeedback.Read)
            .RunAsync(cancellationToken);
    }

    // Several tenants can share an override database, so recovery visits each distinct database once.
    private static Tenant[] OutboxDatabases(Microsoft.Extensions.Configuration.IConfiguration config, IServiceProvider services)
    {
        var primary = services.GetRequiredService<TenantDatabases>().Primary;
        var overrides = JsonSerializer.Deserialize(config["OMNY_TENANT_DATABASES_JSON"] ?? "{}",
            OmnyHostJson.Default.DictionaryStringString) ?? new();
        foreach (var item in config.GetSection("Omny:TenantDatabases").GetChildren())
            if (item.Value is { Length: > 0 } value)
                overrides.TryAdd(item.Key, value);
        return [new Tenant(""), .. overrides.Where(entry => !string.Equals(entry.Value, primary, StringComparison.Ordinal))
            .DistinctBy(entry => entry.Value, StringComparer.Ordinal).Select(entry => new Tenant(entry.Key))];
    }

    private static bool IsLoopbackHost(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);
}

public sealed record OmnyConfigurationDatabase(ISql Sql);

internal sealed class ConfiguredTenantOidc(Microsoft.Extensions.Configuration.IConfiguration configuration,
    Dictionary<string, OmnyTenantSettings> deployment) : ITenantOidcProvider
{
    public ValueTask<TenantOidc?> FindAsync(Tenant tenant, CancellationToken cancellationToken)
    {
        var section = configuration.GetSection("Omny:Oidc").GetSection(tenant.Id);
        var configured = deployment.Values.Where(candidate => candidate.Id == tenant.Id).ToArray();
        if (configured.Select(candidate => (candidate.Issuer, candidate.Audience, candidate.ClientId, candidate.CallbackUrl,
                candidate.LoginUrl, candidate.LogoutUrl, candidate.ClientSecret, candidate.Scopes)).Distinct().Skip(1).Any())
            throw new InvalidOperationException($"Aliases for tenant '{tenant.Id}' must share one OIDC configuration.");
        var settings = configured.FirstOrDefault();
        return ValueTask.FromResult(Uri.TryCreate(section["Issuer"] ?? settings?.Issuer
                ?? configuration["OMNY_DEFAULT_OIDC_ISSUER"], UriKind.Absolute, out var issuer)
            && (section["Audience"] ?? settings?.Audience
                ?? configuration["OMNY_DEFAULT_OIDC_AUDIENCE"]) is { Length: > 0 } audience
                ? new TenantOidc(issuer, audience,
                    section["ClientId"] ?? settings?.ClientId ?? configuration["OMNY_OIDC_CLIENT_ID"] ?? audience,
                    section["CallbackUrl"] ?? settings?.CallbackUrl ?? configuration["OMNY_OIDC_CALLBACK_URL"],
                    section["LoginUrl"] ?? settings?.LoginUrl ?? configuration["OMNY_OIDC_LOGIN_URL"],
                    section["LogoutUrl"] ?? settings?.LogoutUrl ?? configuration["OMNY_OIDC_LOGOUT_URL"],
                    section["ClientSecret"] ?? settings?.ClientSecret ?? configuration["OMNY_OIDC_CLIENT_SECRET"],
                    section["Scopes"] ?? settings?.Scopes ?? "openid email profile") : null);
    }
}

public sealed record OmnyTenantSettings(string Id, string? Issuer, string? Audience, string? Type, string? Subtype,
    string? TimeZone, string? OwnerIssuer, string? OwnerSubject, string? ClientId, string? CallbackUrl,
    string? LoginUrl, string? LogoutUrl, string? ClientSecret, string? Scopes);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Dictionary<string, OmnyTenantSettings>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class OmnyHostJson : JsonSerializerContext;

internal sealed class LocalCacheTable(IAmazonDynamoDB client, string table) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) =>
        DynamoDbTenantCacheStore.CreateTableAsync(client, table, cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
