using System.Collections.Concurrent;
using System.Net;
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
    bool allowLoopbackHttp = false, bool requireVerifiedEmail = false, IVerifiedEmails? verifiedEmails = null)
{
    public const string StateCookieName = "__Host-omny_oidc_state";
    public const string RefreshCookieName = "__Secure-omny_oidc_refresh";
    public const string SignedOutCookieName = "__Secure-omny_oidc_signed_out";
    /// <summary>Use this path for a logout URL that several tenant hosts share. It sends each person back to their own host.</summary>
    public const string SignedOutPath = "/auth/oidc/signed-out";
    private const string RefusedSignUp = "PreSignUp failed with error ";
    private static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RefreshCookieLifetime = TimeSpan.FromDays(30);
    private readonly HttpClient http = clients.CreateClient("omny-oidc");
    private readonly ConcurrentDictionary<Uri, ConfigurationManager<OpenIdConnectConfiguration>> metadata = new();

    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/auth/oidc/login", (RequestDelegate)Start);
        routes.MapGet("/auth/oidc/callback", (RequestDelegate)Callback);
        routes.MapGet("/auth/oidc/logout", (RequestDelegate)Logout);
        routes.MapGet(SignedOutPath, (RequestDelegate)SignedOut);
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

    private Task Start(HttpContext context) =>
        StartAsync(context, SafeReturnUrl(context.Request.Query["returnUrl"].ToString()), isRetry: false);

    private async Task StartAsync(HttpContext context, string returnUrl, bool isRetry)
    {
        context.Response.Headers.CacheControl = "no-store";
        var resolved = await FindTenantConfigurationAsync(context, context.RequestAborted);
        if (resolved is null || !ValidCallback(resolved.Value.Configuration.CallbackUrl))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("No sign-in is set up for this address.", context.RequestAborted);
            return;
        }
        var (tenant, configuration) = resolved.Value;
        var document = await GetMetadataAsync(configuration, context.RequestAborted);
        if (document?.AuthorizationEndpoint is not { Length: > 0 } endpoint)
        {
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            return;
        }

        var state = CreateState(context.Request.Host.Host, configuration.CallbackUrl!);
        var verifier = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var transaction = new OidcTransaction(state, verifier, returnUrl, isRetry);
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
        // A provider accepts only the callback URLs it was given, so tenant hosts can share one. The host that started
        // the sign-in is in the state. Only it has the state cookie and the verifier, so nothing here can use the code.
        if (StateHost(context.Request.Query["state"].ToString()) is { } startedOn
            && startedOn != TenantDirectory.Normalize(context.Request.Host.Host))
        {
            await RelayAsync(context, startedOn);
            return;
        }
        var encodedTransaction = context.Request.Cookies[StateCookieName];
        context.Response.Cookies.Delete(StateCookieName, new CookieOptions
        {
            HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = "/", IsEssential = true
        });
        if (string.IsNullOrWhiteSpace(encodedTransaction) ||
            !TryDecodeTransaction(encodedTransaction, out var transaction) ||
            !FixedEquals(transaction.State, context.Request.Query["state"].ToString()))
        {
            await ProblemAsync(context, StatusCodes.Status400BadRequest, "This sign-in has expired.");
            return;
        }
        if (string.IsNullOrWhiteSpace(context.Request.Query["code"]))
        {
            var description = context.Request.Query["error_description"].ToString();
            // Cognito reports this once, after it adds Google or Apple to an account that exists. The next try works.
            if (!transaction.IsRetry && description.Contains("Already found an entry for username", StringComparison.Ordinal))
                await StartAsync(context, transaction.ReturnUrl, isRetry: true);
            else
                await ProblemAsync(context, StatusCodes.Status403Forbidden,
                    description.StartsWith(RefusedSignUp, StringComparison.Ordinal)
                        ? description[RefusedSignUp.Length..].TrimEnd('.', ' ') + "." : "Sign-in did not finish.");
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
        var email = VerifiedEmail(response.IdToken, document.Issuer, ClientId(configuration), identity.Subject.Subject);
        if (requireVerifiedEmail && email is null)
        {
            await ProblemAsync(context, StatusCodes.Status403Forbidden, "Confirm your email address first, and then sign in again.");
            return;
        }
        if (email is not null && verifiedEmails is not null)
            await verifiedEmails.SaveAsync(identity.Subject, email, context.RequestAborted);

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

    // The token comes straight from the provider over TLS, so OpenID Connect lets these checks replace its signature.
    internal static bool HasVerifiedEmail(string? idToken, string issuer, string clientId, string subject) =>
        VerifiedEmail(idToken, issuer, clientId, subject) is not null;

    internal static string? VerifiedEmail(string? idToken, string issuer, string clientId, string subject)
    {
        if (idToken?.Split('.') is not [_, var payload, _]) return null;
        try
        {
            using var json = JsonDocument.Parse(Base64UrlDecode(payload));
            var claims = json.RootElement;
            return ReadString(claims, "iss") == issuer && ReadString(claims, "sub") == subject
                && claims.TryGetProperty("aud", out var audience) && (audience.ValueKind == JsonValueKind.Array
                    ? audience.EnumerateArray().Any(item => item.ValueEquals(clientId))
                    : audience.ValueKind == JsonValueKind.String && audience.ValueEquals(clientId))
                && ReadString(claims, "email") is { Length: > 0 } email
                // Some providers send text instead of a boolean.
                && claims.TryGetProperty("email_verified", out var verified)
                && (verified.ValueKind == JsonValueKind.True || verified.ValueKind == JsonValueKind.String && verified.ValueEquals("true"))
            ? email : null;
        }
        catch (Exception exception) when (exception is FormatException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static Task ProblemAsync(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/html; charset=utf-8";
        return context.Response.WriteAsync($$"""
            <!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width">
            <title>Sign-in did not finish</title>
            <style>body{font:1.125rem/1.5 system-ui,sans-serif;max-width:32rem;margin:20vh auto;padding:0 1.5rem}h1{font-size:1.75rem;line-height:1.2}</style>
            <h1>You are not signed in</h1><p>{{WebUtility.HtmlEncode(message)}}</p>
            <p><a href="/auth/oidc/login">Try again</a> or <a href="/">go to the home page</a>.</p></html>
            """, context.RequestAborted);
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
        var signedOut = new Uri(logoutUrl);
        var host = TenantDirectory.Normalize(context.Request.Host.Host);
        if (signedOut.AbsolutePath == SignedOutPath && host.EndsWith("." + signedOut.IdnHost, StringComparison.Ordinal))
            context.Response.Cookies.Append(SignedOutCookieName, host, SignedOutCookieOptions(signedOut.IdnHost));
        var logoutEndpoint = new Uri(new Uri(loginUrl.TrimEnd('/') + "/"), "logout");
        context.Response.Redirect(WithQuery(logoutEndpoint, new Dictionary<string, string>
        {
            ["client_id"] = ClientId(configuration),
            ["logout_uri"] = logoutUrl
        }).AbsoluteUri);
    }

    private async Task RelayAsync(HttpContext context, string host)
    {
        if (await FindTenantConfigurationAsync(host, context.RequestAborted) is not { Configuration.CallbackUrl: { } callback }
            || !ValidCallback(callback))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        context.Response.Redirect(new UriBuilder(callback)
        {
            Host = host, Query = context.Request.QueryString.Value
        }.Uri.AbsoluteUri);
    }

    private async Task SignedOut(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        var current = TenantDirectory.Normalize(context.Request.Host.Host);
        var host = context.Request.Cookies[SignedOutCookieName];
        if (host is not null)
            context.Response.Cookies.Delete(SignedOutCookieName, SignedOutCookieOptions(current));
        // Any subdomain can write this cookie, so return only to a host that belongs to a tenant.
        context.Response.Redirect(host is not null && host.EndsWith("." + current, StringComparison.Ordinal)
            && await FindTenantConfigurationAsync(host, context.RequestAborted) is { Configuration.LogoutUrl: { } logoutUrl }
            && ValidCallback(logoutUrl)
                ? new UriBuilder(logoutUrl) { Host = host, Path = "/", Query = "" }.Uri.AbsoluteUri
                : "/");
    }

    /// <summary>Adds the tenant's host to the state when the provider will return to another one.</summary>
    internal static string CreateState(string host, string callback)
    {
        var random = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        host = TenantDirectory.Normalize(host);
        return host == new Uri(callback).IdnHost ? random : random + "." + Base64UrlEncode(Encoding.ASCII.GetBytes(host));
    }

    internal static string? StateHost(string state)
    {
        var separator = state.IndexOf('.');
        if (separator < 0) return null;
        try
        {
            var host = Encoding.ASCII.GetString(Base64UrlDecode(state[(separator + 1)..]));
            return Uri.CheckHostName(host) == UriHostNameType.Dns ? TenantDirectory.Normalize(host) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private ValueTask<(Tenant Tenant, TenantOidc Configuration)?> FindTenantConfigurationAsync(HttpContext context,
        CancellationToken cancellationToken) => FindTenantConfigurationAsync(context.Request.Host.Host, cancellationToken);

    private async ValueTask<(Tenant Tenant, TenantOidc Configuration)?> FindTenantConfigurationAsync(string host,
        CancellationToken cancellationToken)
    {
        var tenant = await tenants.FindAsync(host, cancellationToken);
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
        return new OidcTokenResponse(ReadString(root, "access_token"), ReadString(root, "refresh_token"), ReadString(root, "id_token"));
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
        transaction = new OidcTransaction("", "", "/", false);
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

    private static CookieOptions SignedOutCookieOptions(string domain) => new()
    {
        HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Domain = domain, Path = SignedOutPath,
        MaxAge = StateLifetime, IsEssential = true
    };

    private static CookieOptions SessionCookieOptions() => new()
    {
        HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true,
        MaxAge = BrowserSessions.IdleLifetime
    };

    private sealed record OidcTransaction(string State, string Verifier, string ReturnUrl, bool IsRetry);
    [JsonSerializable(typeof(OidcTransaction))]
    private sealed partial class BrowserOidcJson : JsonSerializerContext;

    internal sealed record OidcTokenResponse(string? AccessToken, string? RefreshToken, string? IdToken);
}
