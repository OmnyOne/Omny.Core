using System.Collections.Concurrent;
using System.Net.Http.Headers;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Omny.Core.Tenancy;
using Omny.Core.Web;

namespace Omny.Core.AspNet;

public static class TenantAuthentication
{
    private static readonly HttpClient DefaultOidcHttpClient = new();

    public static ApiAuthorization UseTenantOidc(this ITenantDirectory tenants, ITenantOidcProvider provider)
    {
        var authenticate = tenants.AuthenticateTenantOidc(provider);
        return async (request, token) => await authenticate(request, token) is not null;
    }

    public static ApiAuthentication AuthenticateTenantOidc(this ITenantDirectory tenants, ITenantOidcProvider provider,
        bool allowLoopbackHttp = false, HttpClient? oidcHttpClient = null)
    {
        var authenticate = tenants.AuthenticateTenantIdentity(provider, allowLoopbackHttp, oidcHttpClient);
        return async (request, token) => (await authenticate(request, token))?.Subject.Subject;
    }

    public static ApiTenantAuthentication AuthenticateTenantIdentity(this ITenantDirectory tenants, ITenantOidcProvider provider,
        bool allowLoopbackHttp = false, HttpClient? oidcHttpClient = null)
    {
        var discovery = new ConcurrentDictionary<Uri, ConfigurationManager<OpenIdConnectConfiguration>>();
        var tokenHandler = new JsonWebTokenHandler();
        var httpClient = oidcHttpClient ?? DefaultOidcHttpClient;
        return async (request, cancellationToken) =>
        {
            if (!AuthenticationHeaderValue.TryParse(request.Authorization, out var header)
                || !header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(header.Parameter) || !tokenHandler.CanReadToken(header.Parameter))
                return null;

            var tenant = await tenants.FindAsync(request.Host, cancellationToken);
            if (tenant is null || await provider.FindAsync(tenant, cancellationToken) is not { } oidc
                || (oidc.Issuer.Scheme != Uri.UriSchemeHttps
                    && !(allowLoopbackHttp && oidc.Issuer.Scheme == Uri.UriSchemeHttp && oidc.Issuer.IsLoopback)))
                return null;

            var manager = discovery.GetOrAdd(oidc.Issuer, issuer =>
                new ConfigurationManager<OpenIdConnectConfiguration>(
                    issuer.AbsoluteUri.TrimEnd('/') + "/.well-known/openid-configuration",
                    new OpenIdConnectConfigurationRetriever(),
                    new HttpDocumentRetriever(httpClient)
                    {
                        RequireHttps = issuer.Scheme == Uri.UriSchemeHttps
                    }));
            try
            {
                var metadata = await manager.GetConfigurationAsync(cancellationToken);
                var issuer = oidc.Issuer.OriginalString;
                if (!string.Equals(metadata.Issuer, issuer, StringComparison.Ordinal))
                    return null;

                var result = await tokenHandler.ValidateTokenAsync(header.Parameter, new TokenValidationParameters
                {
                    ValidIssuer = issuer,
                    ValidateAudience = false,
                    ClockSkew = TimeSpan.Zero,
                    IssuerSigningKeys = metadata.SigningKeys,
                    RequireSignedTokens = true,
                    ValidateIssuerSigningKey = true,
                    ValidateLifetime = true
                });
                if (result.Exception is SecurityTokenSignatureKeyNotFoundException)
                    manager.RequestRefresh();

                if (!result.IsValid || result.SecurityToken is not JsonWebToken token || token.Subject.Length == 0)
                    return null;
                var tokenUse = token.Claims.FirstOrDefault(claim => claim.Type == "token_use")?.Value;
                var audienceMatches = token.Audiences.Contains(oidc.Audience, StringComparer.Ordinal);
                if (tokenUse is not null)
                {
                    var clientId = token.Claims.FirstOrDefault(claim => claim.Type == "client_id")?.Value;
                    audienceMatches = tokenUse == "access" && clientId == oidc.Audience;
                }
                return audienceMatches ? new ApiTenantIdentity(tenant, new TenantSubject(issuer, token.Subject)) : null;
            }
            catch (InvalidOperationException)
            {
                return null; // Discovery unavailable. Protected routes fail closed.
            }
        };
    }

    public static TenantDatabases GetOmnyDatabases(this IConfiguration configuration, TenantDatabaseLookup? lookup = null) =>
        new(configuration["OMNY_DATABASE"] ?? configuration.GetConnectionString("omny-db")
            ?? throw new InvalidOperationException("Set OMNY_DATABASE or ConnectionStrings__omny-db."), lookup);
}
