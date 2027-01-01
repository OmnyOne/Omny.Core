using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Omny.Core.Tenancy;
using Omny.Core.Web;

namespace Omny.Core.AspNet;

public sealed class BrowserSessionEndpoints(ITenantDirectory tenants, ITenantOidcProvider oidc,
    BrowserSessions sessions, ApiTenantAuthentication authenticateBearer, BrowserOidcEndpoints browserOidc,
    bool allowLoopbackHttp = false)
{
    public async ValueTask<ApiTenantIdentity?> AuthenticateAsync(ApiRequest request, CancellationToken token)
    {
        if (!string.IsNullOrEmpty(request.Authorization))
            return await authenticateBearer(request, token);
        if (BrowserSessions.ReadCookie(request.Header("Cookie")) is not { } cookie
            || await tenants.FindAsync(request.Host, token) is not { } tenant)
            return null;
        return await AuthenticateCookieAsync(tenant, Scope(tenant, request.Host), cookie, token);
    }

    public void Map(IEndpointRouteBuilder routes, string path = "/auth/session")
    {
        routes.MapPost(path, (RequestDelegate)Create);
        routes.MapPost(path + "/refresh", (RequestDelegate)Refresh);
        routes.MapDelete(path, (RequestDelegate)Remove);
        routes.MapDelete(path + "s", (RequestDelegate)Revoke);
    }

    public IApplicationBuilder UseCsrfProtection(IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            if (request.Method is not ("GET" or "HEAD" or "OPTIONS")
                && BrowserSessions.ReadCookie(request.Headers.Cookie) is not null && !IsSameOrigin(request, allowLoopbackHttp))
            {
                context.Response.Headers.CacheControl = "no-store";
                context.Response.StatusCode = 403;
                return;
            }
            await next(context);
        });

    private async Task Create(HttpContext context)
    {
        if (!Prepare(context))
            return;
        var request = context.Request;
        var input = new ApiRequest(request.Host.Host, request.Path, "", request.Headers.Authorization, "",
            new Dictionary<string, string>());
        var principal = await authenticateBearer(input, context.RequestAborted);
        if (principal is null)
        {
            context.Response.StatusCode = 401;
            context.Response.Headers.WWWAuthenticate = "Bearer";
            return;
        }
        var scope = Scope(principal.Tenant, request.Host.Host);
        if (BrowserSessions.ReadCookie(request.Headers.Cookie) is { } old)
            await sessions.RemoveAsync(scope, old, context.RequestAborted);
        var cookie = await sessions.CreateAsync(scope, principal.Subject, context.RequestAborted);
        SetCookie(context, cookie);
    }

    private async Task Refresh(HttpContext context)
    {
        if (!Prepare(context))
            return;
        var request = context.Request;
        var token = context.RequestAborted;
        if (BrowserSessions.ReadCookie(request.Headers.Cookie) is not { } cookie
            || await tenants.FindAsync(request.Host.Host, token) is not { } tenant)
        {
            context.Response.StatusCode = 401;
            return;
        }
        var scope = Scope(tenant, request.Host.Host);
        if (await AuthenticateCookieAsync(tenant, scope, cookie, token) is not { } identity)
        {
            context.Response.StatusCode = 401;
            return;
        }
        var providerRefresh = BrowserOidcEndpoints.TryReadRefreshCookie(request.Headers.Cookie, out var boundSession,
            out var refreshToken) && boundSession == cookie ? refreshToken : null;
        if (providerRefresh is not null && await oidc.FindAsync(tenant, token) is { } configuration)
        {
            var refreshed = await browserOidc.RefreshProviderTokenAsync(configuration, providerRefresh, token);
            var accessToken = refreshed?.AccessToken;
            var refreshedIdentity = accessToken is { Length: > 0 }
                ? await authenticateBearer(new ApiRequest(request.Host.Host, request.Path, "", "Bearer " + accessToken,
                    "", new Dictionary<string, string>()), token)
                : null;
            if (refreshedIdentity is null || refreshedIdentity.Subject != identity.Subject)
            {
                await sessions.RemoveAsync(scope, cookie, token);
                context.Response.Cookies.Delete(BrowserSessions.CookieName, CookieOptions());
                BrowserOidcEndpoints.ClearRefreshCookie(context);
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            providerRefresh = refreshed?.RefreshToken ?? providerRefresh;
        }
        if (await sessions.RotateAsync(scope, cookie, token) is not { } rotated)
        {
            context.Response.Cookies.Delete(BrowserSessions.CookieName, CookieOptions());
            BrowserOidcEndpoints.ClearRefreshCookie(context);
            context.Response.StatusCode = 401;
            return;
        }
        SetCookie(context, rotated);
        if (providerRefresh is not null)
            BrowserOidcEndpoints.SetRefreshCookie(context, rotated, providerRefresh);
        else
            BrowserOidcEndpoints.ClearRefreshCookie(context);
    }

    private async Task Remove(HttpContext context)
    {
        if (!Prepare(context))
            return;
        var request = context.Request;
        var token = context.RequestAborted;
        if (BrowserSessions.ReadCookie(request.Headers.Cookie) is { } cookie
            && await tenants.FindAsync(request.Host.Host, token) is { } tenant)
        {
            if (BrowserOidcEndpoints.TryReadRefreshCookie(request.Headers.Cookie, out var boundSession, out var refreshToken)
                && boundSession == cookie && await oidc.FindAsync(tenant, token) is { } configuration)
                await RevokeProviderTokenAsync(configuration, refreshToken, token);
            await sessions.RemoveAsync(Scope(tenant, request.Host.Host), cookie, token);
        }
        context.Response.Cookies.Delete(BrowserSessions.CookieName, CookieOptions());
        BrowserOidcEndpoints.ClearRefreshCookie(context);
        context.Response.StatusCode = 204;
    }

    private async Task Revoke(HttpContext context)
    {
        if (!Prepare(context))
            return;
        var request = context.Request;
        var token = context.RequestAborted;
        if (BrowserSessions.ReadCookie(request.Headers.Cookie) is not { } cookie
            || await tenants.FindAsync(request.Host.Host, token) is not { } tenant
            || await AuthenticateCookieAsync(tenant, Scope(tenant, request.Host.Host), cookie, token) is not { } identity)
        {
            context.Response.StatusCode = 401;
            return;
        }
        await sessions.RevokeAsync(Scope(tenant, request.Host.Host), identity.Subject, token);
        if (BrowserOidcEndpoints.TryReadRefreshCookie(request.Headers.Cookie, out var boundSession, out var refreshToken)
            && boundSession == cookie && await oidc.FindAsync(tenant, token) is { } configuration)
            await RevokeProviderTokenAsync(configuration, refreshToken, token);
        context.Response.Cookies.Delete(BrowserSessions.CookieName, CookieOptions());
        BrowserOidcEndpoints.ClearRefreshCookie(context);
        context.Response.StatusCode = 204;
    }

    private async ValueTask<ApiTenantIdentity?> AuthenticateCookieAsync(Tenant tenant, SessionScope scope,
        string token, CancellationToken cancellationToken)
    {
        var subject = await sessions.FindAsync(scope, token, cancellationToken);
        return subject is not null && await oidc.FindAsync(tenant, cancellationToken) is { } configuration
            && subject.Issuer == configuration.Issuer.OriginalString ? new(tenant, subject) : null;
    }

    private bool Prepare(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (IsSameOrigin(context.Request, allowLoopbackHttp))
            return true;
        context.Response.StatusCode = 403;
        return false;
    }

    internal static bool IsSameOrigin(HttpRequest request, bool allowLoopbackHttp)
    {
        if (request.Headers[BrowserSessions.CsrfHeader] != "1"
            || request.Headers["Sec-Fetch-Site"] != "same-origin")
            return false;
        var scheme = allowLoopbackHttp && !request.IsHttps
            && Uri.TryCreate("http://" + request.Host, UriKind.Absolute, out var local) && BrowserOidcEndpoints.IsLocalHost(local) ? "http" : "https";
        return Uri.TryCreate(scheme + "://" + request.Host, UriKind.Absolute, out var destination)
            && request.Headers.Origin == destination.GetLeftPart(UriPartial.Authority);
    }

    private static SessionScope Scope(Tenant tenant, string domain) => new(tenant.Id, TenantDirectory.Normalize(domain));

    private async ValueTask RevokeProviderTokenAsync(TenantOidc configuration, string refreshToken, CancellationToken token)
    {
        try { await browserOidc.RevokeProviderTokenAsync(configuration, refreshToken, token); }
        catch (HttpRequestException) { }
        catch (TaskCanceledException) { }
    }

    private static CookieOptions CookieOptions() => new()
    {
        HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true
    };

    private static void SetCookie(HttpContext context, string value)
    {
        var options = CookieOptions();
        options.MaxAge = BrowserSessions.IdleLifetime;
        context.Response.Cookies.Append(BrowserSessions.CookieName, value, options);
        context.Response.StatusCode = 204;
    }
}
