using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Omny.Core.AspNet;
using Omny.Core.Tenancy;
using Omny.Core.Web;

var context = new DefaultHttpContext();
await using var body = new MemoryStream();
context.Response.Body = body;
var response = new ApiResponse(200, "\uFEFFName,Email\n", "text/csv; charset=utf-8")
{
    Headers = new Dictionary<string, string>
    {
        ["Content-Disposition"] = "attachment; filename=members-all-20300101.csv"
    },
    CacheControl = "no-store"
};
await ApiResponseWriter.WriteAsync(context.Response, response, CancellationToken.None);
if (context.Response.StatusCode != 200 || context.Response.ContentType != "text/csv; charset=utf-8"
    || context.Response.Headers.ContentDisposition != "attachment; filename=members-all-20300101.csv"
    || context.Response.Headers.CacheControl != "no-store")
    throw new InvalidOperationException("The response status or headers were not written to ASP.NET Core.");
var actualBody = System.Text.Encoding.UTF8.GetString(body.ToArray());
if (actualBody != response.Body)
    throw new InvalidOperationException($"The response body was not written to ASP.NET Core. Expected {response.Body.Length} chars, got {actualBody.Length}.");

var headContext = new DefaultHttpContext();
await using var headBody = new MemoryStream();
headContext.Response.Body = headBody;
await ApiResponseWriter.WriteAsync(headContext.Response, response, CancellationToken.None, isHead: true);
if (headBody.Length != 0 || headContext.Response.Headers.ContentDisposition != response.Headers["Content-Disposition"])
    throw new InvalidOperationException("HEAD responses must retain headers and omit the body.");
Console.WriteLine("PASS API response headers, content type, body, cache policy, and HEAD handling");

foreach (var (address, local) in new[]
{
    ("http://localhost:5080/auth/oidc/callback", true), ("http://127.0.0.1/", true), ("http://tenant-two.localhost:5080/", true),
    ("http://localhost.example.test/", false), ("http://tenantlocalhost/", false)
})
    if (BrowserOidcEndpoints.IsLocalHost(new Uri(address)) != local)
        throw new InvalidOperationException($"{address} must {(local ? "" : "not ")}count as a local host.");
Console.WriteLine("PASS local tenant hosts are limited to loopback names");

foreach (var (host, origin, allowLoopbackHttp, allowed) in new[]
{
    ("tenant-two.localhost:5080", "http://tenant-two.localhost:5080", true, true),
    ("tenant-two.localhost:5080", "http://tenant-three.localhost:5080", true, false),
    ("tenant-two.localhost:5080", "http://tenant-two.localhost:5080", false, false),
    ("tenant.example.test", "http://tenant.example.test", true, false),
    ("tenant.example.test", "https://tenant.example.test", true, true)
})
{
    var request = new DefaultHttpContext().Request;
    request.Scheme = "http";
    request.Host = new HostString(host);
    request.Headers.Origin = origin;
    request.Headers["Sec-Fetch-Site"] = "same-origin";
    request.Headers["X-Omny-CSRF"] = "1";
    if (BrowserSessionEndpoints.IsSameOrigin(request, allowLoopbackHttp) != allowed)
        throw new InvalidOperationException($"{origin} to {host} must {(allowed ? "" : "not ")}pass the same-origin check.");
}
Console.WriteLine("PASS plain HTTP writes need an allowed local host and its exact origin");

// Tenants under one domain share its callback and logout URL, because an identity provider accepts only listed ones.
var hosted = new Tenant("hosted");
var directory = new DomainTenants([new("north.app.example.test", hosted), new("other.example.test", hosted)]);
var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.WebHost.UseUrls("http://127.0.0.1:0");
await using var app = builder.Build();
var provider = new ProviderStub();
var sessionStore = new SessionCounter();
new BrowserOidcEndpoints(directory, new SharedOidc(), new BrowserSessions(sessionStore), (request, _) =>
    ValueTask.FromResult<ApiTenantIdentity?>(new(hosted, new("https://login.example.test", "person"))), new Clients(provider),
    requireVerifiedEmail: true).Map(app);
await app.StartAsync();
using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new Uri(app.Urls.Single()) };
const string callback = "https://app.example.test/auth/oidc/callback";

if (BrowserOidcEndpoints.StateHost(BrowserOidcEndpoints.CreateState("app.example.test", callback)) is not null)
    throw new InvalidOperationException("The callback's own host needs no relay.");
foreach (var host in new[] { "north.app.example.test", "other.example.test" })
{
    var state = BrowserOidcEndpoints.CreateState(host, callback);
    Expect(await GetAsync("app.example.test", $"/auth/oidc/callback?code=a%2Bb&state={state}"), HttpStatusCode.Redirect,
        $"https://{host}/auth/oidc/callback?code=a%2Bb&state={state}");
    // The tenant's own host never relays again. Without its state cookie, it refuses the code.
    Expect(await GetAsync(host, $"/auth/oidc/callback?code=a&state={state}"), HttpStatusCode.BadRequest, null);
}
foreach (var state in new[] { BrowserOidcEndpoints.CreateState("attacker.example", callback), "random.!!!", "random.", "random" })
    Expect(await GetAsync("app.example.test", $"/auth/oidc/callback?code=a&state={state}"), HttpStatusCode.BadRequest, null);
Console.WriteLine("PASS a shared callback returns only to the tenant host that started the sign-in");

var signOut = await GetAsync("north.app.example.test", "/auth/oidc/logout");
var signedOutCookie = signOut.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(BrowserOidcEndpoints.SignedOutCookieName, StringComparison.Ordinal));
if (!signedOutCookie.Contains("=north.app.example.test;") || !signedOutCookie.Contains("domain=app.example.test") || !signedOutCookie.Contains("secure")
    || !signOut.Headers.Location!.Query.Contains(Uri.EscapeDataString("https://app.example.test" + BrowserOidcEndpoints.SignedOutPath)))
    throw new InvalidOperationException("Sign-out must remember the tenant's host for the shared logout URL: " + signedOutCookie);
if ((await GetAsync("other.example.test", "/auth/oidc/logout")).Headers.GetValues("Set-Cookie").Any(value => value.StartsWith(BrowserOidcEndpoints.SignedOutCookieName, StringComparison.Ordinal)))
    throw new InvalidOperationException("A host outside the shared domain cannot set its cookie.");
foreach (var (cookie, location) in new[]
{
    ("north.app.example.test", "https://north.app.example.test/"), ("unknown.app.example.test", "/"), ("attacker.example", "/"),
    ("other.example.test", "/"), (null, "/")
})
    Expect(await GetAsync("app.example.test", BrowserOidcEndpoints.SignedOutPath,
        cookie is null ? null : $"{BrowserOidcEndpoints.SignedOutCookieName}={cookie}"), HttpStatusCode.Redirect, location);
Console.WriteLine("PASS a shared logout URL returns only to a known tenant host under its domain");

foreach (var (claims, signsIn) in new[]
{
    ("""{"iss":"https://login.example.test","aud":"client","sub":"person","email":"a@example.test","email_verified":true}""", true),
    ("""{"iss":"https://login.example.test","aud":["other","client"],"sub":"person","email":"a@example.test","email_verified":"true"}""", true),
    ("""{"iss":"https://login.example.test","aud":"client","sub":"person","email":"a@example.test","email_verified":false}""", false),
    ("""{"iss":"https://login.example.test","aud":"client","sub":"person","email":"a@example.test"}""", false),
    ("""{"iss":"https://login.example.test","aud":"client","sub":"person","email_verified":true}""", false),
    ("""{"iss":"https://login.example.test","aud":"client","sub":"other","email":"a@example.test","email_verified":true}""", false),
    ("""{"iss":"https://login.example.test","aud":"other","sub":"person","email":"a@example.test","email_verified":true}""", false),
    ("""{"iss":"https://other.example.test","aud":"client","sub":"person","email":"a@example.test","email_verified":true}""", false),
    ("[]", false), (null, false)
})
{
    provider.IdTokenClaims = claims;
    var sessionsBefore = sessionStore.Created;
    var (state, cookie) = await StartSignInAsync();
    var result = await GetAsync("north.app.example.test", $"/auth/oidc/callback?code=a&state={state}", cookie);
    Expect(result, signsIn ? HttpStatusCode.Redirect : HttpStatusCode.Forbidden, signsIn ? "/bookings" : null);
    if (sessionStore.Created != sessionsBefore + (signsIn ? 1 : 0) || !signsIn && result.Headers.Contains("Set-Cookie")
        && result.Headers.GetValues("Set-Cookie").Any(value => value.StartsWith(BrowserSessions.CookieName, StringComparison.Ordinal)))
        throw new InvalidOperationException($"Only a verified email may get a session: {claims}");
}
Console.WriteLine("PASS sign-in needs an ID token for this client and person with a verified email");

var (firstState, firstCookie) = await StartSignInAsync();
const string linked = "&error=invalid_request&error_description=Already+found+an+entry+for+username+google_1";
var retried = await GetAsync("north.app.example.test", $"/auth/oidc/callback?state={firstState}{linked}", firstCookie);
if (retried.StatusCode != HttpStatusCode.Redirect || retried.Headers.Location!.Host != "login.example.test")
    throw new InvalidOperationException("The first sign-in after linking must start again.");
var (secondState, secondCookie) = ReadSignIn(retried);
Expect(await GetAsync("north.app.example.test", $"/auth/oidc/callback?state={secondState}{linked}", secondCookie), HttpStatusCode.Forbidden, null);

var (refusedState, refusedCookie) = await StartSignInAsync();
var refused = await GetAsync("north.app.example.test", $"/auth/oidc/callback?state={refusedState}&error=invalid_request"
    + "&error_description=PreSignUp+failed+with+error+By+%3Cb%3Einvitation%3C%2Fb%3E.+", refusedCookie);
if (!(await refused.Content.ReadAsStringAsync()).Contains("<p>By &lt;b&gt;invitation&lt;/b&gt;.</p>", StringComparison.Ordinal))
    throw new InvalidOperationException("A refused sign-up must say why, without letting the text add markup.");
Console.WriteLine("PASS a linked account retries once, and a refused sign-up says why");

async Task<(string State, string Cookie)> StartSignInAsync() =>
    ReadSignIn(await GetAsync("north.app.example.test", "/auth/oidc/login?returnUrl=/bookings"));

static (string State, string Cookie) ReadSignIn(HttpResponseMessage response) =>
    (Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(response.Headers.Location!.Query)["state"].ToString(),
        response.Headers.GetValues("Set-Cookie").Last(value => value.StartsWith(BrowserOidcEndpoints.StateCookieName, StringComparison.Ordinal)).Split(';')[0]);

async Task<HttpResponseMessage> GetAsync(string host, string path, string? cookie = null)
{
    using var request = new HttpRequestMessage(System.Net.Http.HttpMethod.Get, path);
    request.Headers.Host = host;
    if (cookie is not null) request.Headers.Add("Cookie", cookie);
    return await http.SendAsync(request);
}

static void Expect(HttpResponseMessage response, HttpStatusCode status, string? location)
{
    if (response.StatusCode != status || response.Headers.Location?.OriginalString != location)
        throw new InvalidOperationException($"{response.RequestMessage!.Headers.Host}{response.RequestMessage.RequestUri!.PathAndQuery}: "
            + $"expected {status} {location}, got {response.StatusCode} {response.Headers.Location?.OriginalString}.");
}

sealed class SharedOidc : ITenantOidcProvider
{
    public ValueTask<TenantOidc?> FindAsync(Tenant tenant, CancellationToken cancellationToken) => ValueTask.FromResult<TenantOidc?>(
        new(new Uri("https://login.example.test"), "client", "client", "https://app.example.test/auth/oidc/callback",
            "https://login.example.test", "https://app.example.test" + BrowserOidcEndpoints.SignedOutPath));
}

sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}

sealed class ProviderStub : HttpMessageHandler
{
    public string? IdTokenClaims { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.AbsolutePath switch
            {
                "/.well-known/openid-configuration" => """
                    {"issuer":"https://login.example.test","authorization_endpoint":"https://login.example.test/authorize",
                     "token_endpoint":"https://login.example.test/token","jwks_uri":"https://login.example.test/keys"}
                    """,
                "/keys" => """{"keys":[]}""",
                _ when IdTokenClaims is null => """{"access_token":"access"}""",
                _ => $$"""{"access_token":"access","id_token":"e30.{{Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(System.Text.Encoding.UTF8.GetBytes(IdTokenClaims))}}.signature"}"""
            })
        });
}

sealed class SessionCounter : IBrowserSessionStore
{
    public int Created { get; private set; }
    public ValueTask CreateAsync(SessionScope scope, string hash, TenantSubject subject, CancellationToken cancellationToken)
    {
        Created++;
        return ValueTask.CompletedTask;
    }
    public ValueTask<TenantSubject?> FindAsync(SessionScope scope, string hash, CancellationToken cancellationToken) => ValueTask.FromResult<TenantSubject?>(null);
    public ValueTask<bool> RotateAsync(SessionScope scope, string hash, string nextHash, CancellationToken cancellationToken) => ValueTask.FromResult(false);
    public ValueTask RemoveAsync(SessionScope scope, string hash, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    public ValueTask<long> RevokeAsync(SessionScope scope, TenantSubject subject, CancellationToken cancellationToken) => ValueTask.FromResult(0L);
}
