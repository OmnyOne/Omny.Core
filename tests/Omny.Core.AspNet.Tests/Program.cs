using Microsoft.AspNetCore.Http;
using Omny.Core.AspNet;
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
