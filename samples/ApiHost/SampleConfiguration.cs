using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Omny.Core.AspNet;
using Omny.Core.Events;
using Omny.Core.Sql.Dapper;
using Omny.Core.Tenancy;
using Omny.Sample.Api;

internal static class SampleConfiguration
{
    public static void AddSample(this WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var deployment = JsonSerializer.Deserialize(config["OMNY_TENANTS_JSON"] ?? "{}", HostJson.Default.DictionaryStringTenantSettings)
            ?? throw new InvalidOperationException("OMNY_TENANTS_JSON must be an object keyed by domain.");
        var localCognito = builder.Environment.IsDevelopment() ? LocalCognitoConfiguration.Read(config["OMNY_COGNITO_CONFIG_FILE"]) : null;
        builder.Services.AddSingleton<ITenantDefinitions>(_ => SampleTenantPlugin.Create(deployment,
            builder.Environment.IsDevelopment(), localCognito?.Issuer, localCognito?.AliceSubject, localCognito?.BobSubject));
        builder.Services.AddSingleton<ITenantOidcProvider>(_ => new ConfiguredOidc(config, deployment.Values, localCognito));
        builder.Services.AddSingleton(provider => new TenantAccess(TenantFeatures.Permissions(),
            SampleTenantPlugin.Roles(localCognito?.Issuer, localCognito?.BobSubject),
            provider.GetRequiredService<PostgresTenantConfiguration>(), provider.GetRequiredService<PostgresTenantConfiguration>()));
        builder.Services.AddSingleton<IVisitStatements, VisitStatements>();
        builder.Services.AddSingleton<IVisitWriter, PostgresVisitWriter>();
        builder.Services.AddSingleton<VisitsApi>();
        builder.Services.AddSingleton(new OmnyEventHandlers((services, transaction) =>
            VisitEvents.Register(transaction, services.GetRequiredService<IVisitStatements>())));
    }
}

internal sealed record LocalCognitoConfiguration(string Issuer, string Audience, string ClientId, string LoginUrl,
    string LogoutUrl, string AliceSubject, string BobSubject)
{
    public static LocalCognitoConfiguration? Read(string? path) => string.IsNullOrWhiteSpace(path) || !File.Exists(path)
        ? null
        : JsonSerializer.Deserialize(File.ReadAllText(path), LocalCognitoJson.Default.LocalCognitoConfiguration);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(LocalCognitoConfiguration))]
internal partial class LocalCognitoJson : JsonSerializerContext;

internal sealed record TenantSettings(string Id, string? Issuer, string? Audience, string? Type, string? Subtype,
    string? TimeZone, string? OwnerIssuer, string? OwnerSubject, string? ClientId, string? CallbackUrl,
    string? LoginUrl, string? LogoutUrl, string? ClientSecret, string? Scopes);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Dictionary<string, TenantSettings>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class HostJson : JsonSerializerContext;

internal sealed class ConfiguredOidc(IConfiguration configuration, IEnumerable<TenantSettings> deploymentTenants,
    LocalCognitoConfiguration? localCognito)
    : ITenantOidcProvider
{
    public ValueTask<TenantOidc?> FindAsync(Tenant tenant, CancellationToken cancellationToken)
    {
        if (localCognito is not null && (tenant.Id is "sample" or "sample-alternate" or "all-year")
            && Uri.TryCreate(localCognito.Issuer, UriKind.Absolute, out var local))
            return ValueTask.FromResult<TenantOidc?>(new(local, localCognito.Audience, localCognito.ClientId,
                configuration["OMNY_OIDC_CALLBACK_URL"], localCognito.LoginUrl,
                configuration["OMNY_OIDC_LOGOUT_URL"] ?? localCognito.LogoutUrl));
        var section = configuration.GetSection("Omny:Oidc").GetSection(tenant.Id);
        var deployment = deploymentTenants.FirstOrDefault(candidate => candidate.Id == tenant.Id);
        return ValueTask.FromResult(Uri.TryCreate(section["Issuer"] ?? deployment?.Issuer
                ?? configuration["OMNY_DEFAULT_OIDC_ISSUER"], UriKind.Absolute, out var issuer)
            && (section["Audience"] ?? deployment?.Audience ?? configuration["OMNY_DEFAULT_OIDC_AUDIENCE"]) is { Length: > 0 } audience
                ? new TenantOidc(issuer, audience, section["ClientId"] ?? deployment?.ClientId
                    ?? configuration["OMNY_OIDC_CLIENT_ID"] ?? audience,
                    section["CallbackUrl"] ?? deployment?.CallbackUrl ?? configuration["OMNY_OIDC_CALLBACK_URL"],
                    section["LoginUrl"] ?? deployment?.LoginUrl ?? configuration["OMNY_OIDC_LOGIN_URL"],
                    section["LogoutUrl"] ?? deployment?.LogoutUrl ?? configuration["OMNY_OIDC_LOGOUT_URL"],
                    section["ClientSecret"] ?? deployment?.ClientSecret ?? configuration["OMNY_OIDC_CLIENT_SECRET"],
                    section["Scopes"] ?? deployment?.Scopes ?? "openid email profile")
                : null);
    }
}
