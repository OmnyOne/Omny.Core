using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Omny.Core.Tenancy;
using Omny.Core.Web;

namespace Omny.Core.AspNet;

public sealed partial class BrowserOidcEndpoints(ITenantDirectory tenants, ITenantOidcProvider oidc,
    BrowserSessions sessions, ApiTenantAuthentication authenticateBearer, IHttpClientFactory clients,
    bool allowLoopbackHttp = false)
{
    public const string StateCookieName = "__Host-omny_oidc_state";
    public const string RefreshCookieName = "__Secure-omny_oidc_refresh";
    private static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RefreshCookieLifetime = TimeSpan.FromDays(30);
    private readonly HttpClient http = clients.CreateClient("omny-oidc");
    private readonly ConcurrentDictionary<Uri, ConfigurationManager<OpenIdConnectConfiguration>> metadata = new();

    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/auth/oidc/login", (RequestDelegate)Start);
        routes.MapGet("/auth/oidc/callback", (RequestDelegate)Callback);
        routes.MapGet("/auth/oidc/logout", (RequestDelegate)Logout);
    }

    internal static bool TryReadRefreshCookie(string? cookies, out string session, out string refreshToken)
    {
        session = "";
        refreshToken = "";
        string? encoded = null;
        foreach (var pair in (cookies ?? "").Split(';'))
        {
            var part = pair.Trim();
            if (!part.StartsWith(RefreshCookieName + "=", StringComparison.Ordinal))
                continue;
            if (encoded is not null)
                return false;
            encoded = part[(RefreshCookieName.Length + 1)..];
        }
        if (encoded is null)
            return false;
        try
        {
            var value = Encoding.UTF8.GetString(Base64UrlDecode(encoded));
            var separator = value.IndexOf('\n');
            if (separator is < 1 || separator == value.Length - 1)
                return false;
            session = value[..separator];
            refreshToken = value[(separator + 1)..];
            return BrowserSessions.ReadCookie($"{BrowserSessions.CookieName}={session}") is not null;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    internal static void SetRefreshCookie(HttpContext context, string session, string refreshToken)
    {
        context.Response.Cookies.Append(RefreshCookieName, Base64UrlEncode(Encoding.UTF8.GetBytes(session + "\n" + refreshToken)),
            new CookieOptions
            {
                HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/auth",
                MaxAge = RefreshCookieLifetime, IsEssential = true
            });
    }

    internal static void ClearRefreshCookie(HttpContext context) =>
        context.Response.Cookies.Delete(RefreshCookieName, new CookieOptions
        {
            HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/auth", IsEssential = true
        });

    internal async ValueTask<OidcTokenResponse?> RefreshProviderTokenAsync(TenantOidc configuration,
        string refreshToken, CancellationToken cancellationToken)
    {
        var document = await GetMetadataAsync(configuration, cancellationToken);
        return document is null ? null : await SendTokenRequestAsync(document, configuration,
            new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken
            }, cancellationToken);
    }

    internal async ValueTask RevokeProviderTokenAsync(TenantOidc configuration, string refreshToken,
        CancellationToken cancellationToken)
    {
        var document = await GetMetadataAsync(configuration, cancellationToken);
        if (document?.RevocationEndpoint is not { Length: > 0 } endpoint)
            return;
        var values = new Dictionary<string, string>
        {
            ["client_id"] = ClientId(configuration),
            ["token"] = refreshToken,
            ["token_type_hint"] = "refresh_token"
        };
        AddClientSecret(values, configuration);
        using var response = await http.PostAsync(endpoint, new FormUrlEncodedContent(values), cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private async Task Start(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        var resolved = await FindTenantConfigurationAsync(context, context.RequestAborted);
        if (resolved is null || !ValidCallback(resolved.Value.Configuration.CallbackUrl))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        var (tenant, configuration) = resolved.Value;
        var document = await GetMetadataAsync(configuration, context.RequestAborted);
        if (document?.AuthorizationEndpoint is not { Length: > 0 } endpoint)
        {
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            return;
        }

        var state = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var verifier = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var returnUrl = SafeReturnUrl(context.Request.Query["returnUrl"].ToString());
        var transaction = new OidcTransaction(state, verifier, returnUrl);
        context.Response.Cookies.Append(StateCookieName, Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(
            transaction, BrowserOidcJson.Default.OidcTransaction)),
            new CookieOptions
            {
                HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = "/",
                MaxAge = StateLifetime, IsEssential = true
            });

        var challenge = Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var authorize = WithQuery(new Uri(endpoint), new Dictionary<string, string>
        {
            ["client_id"] = ClientId(configuration),
            ["response_type"] = "code",
            ["scope"] = configuration.Scopes,
            ["redirect_uri"] = configuration.CallbackUrl!,
            ["state"] = state,
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = challenge
        });
        context.Response.Redirect(authorize.AbsoluteUri);
    }

    private async Task Callback(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        var encodedTransaction = context.Request.Cookies[StateCookieName];
        context.Response.Cookies.Delete(StateCookieName, new CookieOptions
        {
            HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = "/", IsEssential = true
        });
        if (string.IsNullOrWhiteSpace(encodedTransaction) ||
            !TryDecodeTransaction(encodedTransaction, out var transaction) ||
            !FixedEquals(transaction.State, context.Request.Query["state"].ToString()) ||
            string.IsNullOrWhiteSpace(context.Request.Query["code"]))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        var resolved = await FindTenantConfigurationAsync(context, context.RequestAborted);
        if (resolved is null || !ValidCallback(resolved.Value.Configuration.CallbackUrl))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        var (tenant, configuration) = resolved.Value;
        var document = await GetMetadataAsync(configuration, context.RequestAborted);
        if (document?.TokenEndpoint is not { Length: > 0 } endpoint)
        {
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            return;
        }
        var response = await SendTokenRequestAsync(document, configuration, new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = context.Request.Query["code"].ToString(),
            ["redirect_uri"] = configuration.CallbackUrl!,
            ["code_verifier"] = transaction.Verifier
        }, context.RequestAborted);
        if (response?.AccessToken is not { Length: > 0 } accessToken)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        var input = new ApiRequest(context.Request.Host.Host, context.Request.Path, "",
            "Bearer " + accessToken, "", new Dictionary<string, string>());
        if (await authenticateBearer(input, context.RequestAborted) is not { } identity || identity.Tenant.Id != tenant.Id)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var scope = new SessionScope(tenant.Id, TenantDirectory.Normalize(context.Request.Host.Host));
        if (BrowserSessions.ReadCookie(context.Request.Headers.Cookie) is { } old)
            await sessions.RemoveAsync(scope, old, context.RequestAborted);
        var session = await sessions.CreateAsync(scope, identity.Subject, context.RequestAborted);
        context.Response.Cookies.Append(BrowserSessions.CookieName, session, SessionCookieOptions());
        if (response.RefreshToken is { Length: > 0 } refreshToken)
            SetRefreshCookie(context, session, refreshToken);
        else
            ClearRefreshCookie(context);
        context.Response.Redirect(transaction.ReturnUrl);
    }

    private async Task Logout(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        var resolved = await FindTenantConfigurationAsync(context, context.RequestAborted);
        if (resolved is null || resolved.Value.Configuration.LoginUrl is not { Length: > 0 } loginUrl
            || resolved.Value.Configuration.LogoutUrl is not { Length: > 0 } logoutUrl
            || !ValidProviderUrl(loginUrl) || !ValidCallback(logoutUrl))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        var (tenant, configuration) = resolved.Value;
        if (BrowserSessions.ReadCookie(context.Request.Headers.Cookie) is { } session)
        {
            if (TryReadRefreshCookie(context.Request.Headers.Cookie, out var boundSession, out var refreshToken)
                && boundSession == session)
            {
                try { await RevokeProviderTokenAsync(configuration, refreshToken, context.RequestAborted); }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) { }
            }
            await sessions.RemoveAsync(new SessionScope(tenant.Id, TenantDirectory.Normalize(context.Request.Host.Host)),
                session, context.RequestAborted);
        }
        context.Response.Cookies.Delete(BrowserSessions.CookieName, new CookieOptions
        {
            HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true
        });
        ClearRefreshCookie(context);
        var logoutEndpoint = new Uri(new Uri(loginUrl.TrimEnd('/') + "/"), "logout");
        context.Response.Redirect(WithQuery(logoutEndpoint, new Dictionary<string, string>
        {
            ["client_id"] = ClientId(configuration),
            ["logout_uri"] = logoutUrl
        }).AbsoluteUri);
    }

    private async ValueTask<(Tenant Tenant, TenantOidc Configuration)?> FindTenantConfigurationAsync(HttpContext context,
        CancellationToken cancellationToken)
    {
        var tenant = await tenants.FindAsync(context.Request.Host.Host, cancellationToken);
        if (tenant is null || await oidc.FindAsync(tenant, cancellationToken) is not { } configuration)
            return null;
        return (tenant, configuration);
    }

    private bool ValidCallback(string? callback) => Uri.TryCreate(callback, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || allowLoopbackHttp && uri.Scheme == Uri.UriSchemeHttp && IsLocalHost(uri));

    /// <summary>Browsers resolve every name under <c>.localhost</c> to the loopback address, so each local tenant can have one.</summary>
    internal static bool IsLocalHost(Uri uri) =>
        uri.IsLoopback || uri.IdnHost.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);

    private bool ValidProviderUrl(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || allowLoopbackHttp && uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);

    private async ValueTask<OpenIdConnectConfiguration?> GetMetadataAsync(TenantOidc configuration,
        CancellationToken cancellationToken)
    {
        if (!ValidProviderUrl(configuration.Issuer.AbsoluteUri))
            return null;
        var manager = metadata.GetOrAdd(configuration.Issuer, issuer => new ConfigurationManager<OpenIdConnectConfiguration>(
            issuer.AbsoluteUri.TrimEnd('/') + "/.well-known/openid-configuration",
            new OpenIdConnectConfigurationRetriever(), new HttpDocumentRetriever(http)
            {
                RequireHttps = issuer.Scheme == Uri.UriSchemeHttps
            }));
        try
        {
            var document = await manager.GetConfigurationAsync(cancellationToken);
            return string.Equals(document.Issuer, configuration.Issuer.OriginalString, StringComparison.Ordinal) ? document : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private async ValueTask<OidcTokenResponse?> SendTokenRequestAsync(OpenIdConnectConfiguration document,
        TenantOidc configuration, Dictionary<string, string> values, CancellationToken cancellationToken)
    {
        values["client_id"] = ClientId(configuration);
        AddClientSecret(values, configuration);
        using var response = await http.PostAsync(document.TokenEndpoint, new FormUrlEncodedContent(values), cancellationToken);
        if (!response.IsSuccessStatusCode)
            return null;
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);
        var root = json.RootElement;
        return new OidcTokenResponse(ReadString(root, "access_token"), ReadString(root, "refresh_token"));
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static void AddClientSecret(Dictionary<string, string> values, TenantOidc configuration)
    {
        if (configuration.ClientSecret is { Length: > 0 } secret)
            values["client_secret"] = secret;
    }

    private static string ClientId(TenantOidc configuration) => configuration.ClientId ?? configuration.Audience;

    private static string SafeReturnUrl(string? value) => !string.IsNullOrWhiteSpace(value) && value.StartsWith('/')
        && !value.StartsWith("//", StringComparison.Ordinal) && !value.Contains('\\')
        ? value : "/";

    private static Uri WithQuery(Uri endpoint, IReadOnlyDictionary<string, string> values)
    {
        var builder = new UriBuilder(endpoint)
        {
            Query = string.Join('&', values.Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)))
        };
        return builder.Uri;
    }

    private static bool TryDecodeTransaction(string encoded, out OidcTransaction transaction)
    {
        transaction = new OidcTransaction("", "", "/");
        try
        {
            transaction = JsonSerializer.Deserialize(Base64UrlDecode(encoded), BrowserOidcJson.Default.OidcTransaction) ?? transaction;
            return transaction.State.Length > 0 && transaction.Verifier.Length > 0;
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return false;
        }
    }

    private static bool FixedEquals(string expected, string actual)
    {
        var left = Encoding.UTF8.GetBytes(expected);
        var right = Encoding.UTF8.GetBytes(actual);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }

    private static string Base64UrlEncode(ReadOnlySpan<byte> value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string value) =>
        Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + new string('=', (4 - value.Length % 4) % 4));

    private static CookieOptions SessionCookieOptions() => new()
    {
        HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true,
        MaxAge = BrowserSessions.IdleLifetime
    };

    private sealed record OidcTransaction(string State, string Verifier, string ReturnUrl);
    [JsonSerializable(typeof(OidcTransaction))]
    private sealed partial class BrowserOidcJson : JsonSerializerContext;

    internal sealed record OidcTokenResponse(string? AccessToken, string? RefreshToken);
}
