using Omny.Core.Tenancy;

internal static class SampleTenantPlugin
{
    public static TenantDefinitions Create(IReadOnlyDictionary<string, TenantSettings> configured, bool development,
        string? localIssuer, string? localAliceSubject, string? localBobSubject)
    {
        if (configured.Count > 0 || !development)
        {
            foreach (var tenant in configured.Values.GroupBy(item => item.Id, StringComparer.Ordinal))
            {
                if (tenant.Select(item => (item.Issuer, item.Audience, item.ClientId, item.CallbackUrl, item.LoginUrl,
                        item.LogoutUrl, item.ClientSecret, item.Scopes)).Distinct().Skip(1).Any())
                    throw new InvalidOperationException($"Aliases for tenant '{tenant.Key}' must share one OIDC configuration.");
            }
            var profiles = configured.Values.Select(item => new Tenant(item.Id)
            {
                Type = item.Type, Subtype = item.Subtype, TimeZone = item.TimeZone
            }).Distinct();
            return new(profiles, configured.Select(item =>
            {
                var settings = item.Value;
                var issuer = settings.OwnerIssuer ?? settings.Issuer;
                if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(settings.OwnerSubject))
                    throw new InvalidOperationException($"Configure an owner issuer and subject for {item.Key}.");
                return new TenantDomain(item.Key, settings.Id, new(issuer, settings.OwnerSubject));
            }));
        }

        var issuerForSample = localIssuer ?? "https://example.test";
        var aliceSubject = localAliceSubject ?? "alice";
        var bobSubject = localBobSubject ?? "bob";
        return new([
            new("sample") { Type = "tennis", Subtype = "seasonal", TimeZone = "America/Toronto" },
            new("sample-alternate") { Type = "tennis", Subtype = "seasonal", TimeZone = "America/Vancouver" },
            new("all-year") { Type = "tennis", Subtype = "all-year", TimeZone = "America/Phoenix" }
        ], [
            new("localhost", "sample", new(issuerForSample, aliceSubject)),
            new("club.example.test", "sample", new(issuerForSample, bobSubject)),
            new("127.0.0.1", "sample-alternate", new(issuerForSample, "local-owner")),
            new("all-year.example.test", "all-year", new(issuerForSample, aliceSubject))
        ]);
    }

    public static TenantRoleAssignments Roles(string? localIssuer, string? localBobSubject) => new(localIssuer is null ? [] : [
        new("sample", new(localIssuer, localBobSubject ?? "bob"), ["scheduler"]),
        new("sample-alternate", new(localIssuer, localBobSubject ?? "bob"), [TenantAccess.AdminRole])
    ]);
}
