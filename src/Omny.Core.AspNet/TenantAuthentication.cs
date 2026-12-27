using System.Collections.Concurrent;
using System.Net.Http.Headers;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Omny.Core.Tenancy;

namespace Omny.Core.AspNet;

public static class TenantAuthentication
{
    public static ApiAuthorization UseTenantOidc(this ITenantDirectory tenants, ITenantOidcProvider provider)
    {
        var discovery = new ConcurrentDictionary<Uri, ConfigurationManager<OpenIdConnectConfiguration>>();
        var tokenHandler = new JsonWebTokenHandler();
        return async (request, cancellationToken) =>
        {
            if (!AuthenticationHeaderValue.TryParse(request.Authorization, out var header)
                || !header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(header.Parameter) || !tokenHandler.CanReadToken(header.Parameter))
                return false;

            var tenant = await tenants.FindAsync(request.Host, cancellationToken);
            if (tenant is null || await provider.FindAsync(tenant, cancellationToken) is not { } oidc
                || oidc.Issuer.Scheme != Uri.UriSchemeHttps)
                return false;

            var manager = discovery.GetOrAdd(oidc.Issuer, issuer =>
                new ConfigurationManager<OpenIdConnectConfiguration>(
                    issuer.AbsoluteUri.TrimEnd('/') + "/.well-known/openid-configuration",
                    new OpenIdConnectConfigurationRetriever()));
            try
            {
                var metadata = await manager.GetConfigurationAsync(cancellationToken);
                var issuer = oidc.Issuer.OriginalString;
                if (!string.Equals(metadata.Issuer, issuer, StringComparison.Ordinal))
                    return false;

                var result = await tokenHandler.ValidateTokenAsync(header.Parameter, new TokenValidationParameters
                {
                    ValidIssuer = issuer,
                    ValidAudience = oidc.Audience,
                    IssuerSigningKeys = metadata.SigningKeys,
                    RequireSignedTokens = true,
                    ValidateIssuerSigningKey = true,
                    ValidateLifetime = true
                });
                if (result.Exception is SecurityTokenSignatureKeyNotFoundException)
                    manager.RequestRefresh();

                return result.IsValid;
            }
            catch (InvalidOperationException)
            {
                return false; // Discovery unavailable. Protected routes fail closed.
            }
        };
    }

    public static TenantDatabases GetOmnyDatabases(this IConfiguration configuration, TenantDatabaseLookup? lookup = null) =>
        new(configuration["OMNY_DATABASE"] ?? configuration.GetConnectionString("omny-db")
            ?? throw new InvalidOperationException("Set OMNY_DATABASE or ConnectionStrings__omny-db."), lookup);
}
