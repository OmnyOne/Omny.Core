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
        var testIssuer = builder.Environment.IsDevelopment() ? config["OMNY_TEST_OIDC_ISSUER"] : null;
        builder.Services.AddSingleton<ITenantDefinitions>(_ => SampleTenantPlugin.Create(deployment, builder.Environment.IsDevelopment(), testIssuer));
        builder.Services.AddSingleton<ITenantOidcProvider>(_ => new ConfiguredOidc(config, deployment.Values, testIssuer is not null));
        builder.Services.AddSingleton(provider => new TenantAccess(TenantFeatures.Permissions(), SampleTenantPlugin.Roles(testIssuer),
            provider.GetRequiredService<PostgresTenantConfiguration>(), provider.GetRequiredService<PostgresTenantConfiguration>()));
        builder.Services.AddSingleton<IVisitStatements, VisitStatements>();
        builder.Services.AddSingleton<IVisitWriter, PostgresVisitWriter>();
        builder.Services.AddSingleton<VisitsApi>();
        builder.Services.AddSingleton(new OmnyEventHandlers((services, transaction) =>
            VisitEvents.Register(transaction, services.GetRequiredService<IVisitStatements>())));
    }
}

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
