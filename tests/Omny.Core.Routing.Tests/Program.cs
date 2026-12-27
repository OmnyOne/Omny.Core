using System.Net;
using System.Net.Http;
using System.Text.Json;
using Omny.Core;
using Omny.Core.Routing;
using Omny.Core.Web;
using Omny.Core.WebAssembly;

var count = 0;
async Task Check(string name, Func<Task> test)
{
    await test(); count++; Console.WriteLine($"PASS {name}");
}
void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected {expected}, got {actual}");
}
async Task<(HttpStatusCode Status, string Body)> Get(RouteTree tree, string path, string method = "GET")
{
    using var request = new HttpRequestMessage(new System.Net.Http.HttpMethod(method), new Uri("https://test" + path));
    using var response = await tree.HandleAsync(request);
    return (response.StatusCode, response.Content is null ? "" : await response.Content.ReadAsStringAsync());
}
void Throws(Action action)
{
    try { action(); } catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return; }
    throw new Exception("Expected mapping to fail");
}

await Check("literal precedence regardless of registration order", async () =>
{
    var tree = new RouteTree();
    tree.MapGet("/users/{name}", (string name) => name);
    tree.MapGet("/users/me", () => "literal");
    Equal("literal", (await Get(tree, "/USERS/ME/")).Body);
    Equal("Ada", (await Get(tree, "/users/Ada")).Body);
});
await Check("matching considers the HTTP method before choosing an endpoint", async () =>
{
    var tree = new RouteTree();
    tree.MapGet("/users/me", () => "literal");
    tree.MapPost("/users/{name}", (string name) => name);
    Equal("me", (await Get(tree, "/users/me", "POST")).Body);
    tree.MapGet("/braces/{{}}", () => "literal braces");
    tree.MapPost("/braces/{name}", (string name) => name);
    Equal("literal braces", (await Get(tree, "/braces/%7B%7D")).Body);
});
await Check("literal branch backtracks when incomplete", async () =>
{
    var tree = new RouteTree();
    tree.MapGet("/a/b/end", () => "literal");
    tree.MapGet("/a/{x}/other", (string x) => x);
    Equal("b", (await Get(tree, "/a/b/other")).Body);
});
await Check("ignored constraints and typed argument errors", async () =>
{
    var tree = new RouteTree();
    tree.MapGet("/text/{id:int:min(1)}", (string id) => id);
    tree.MapGet("/regex/{id:regex(a=b)}", (string id) => id);
    Equal("ignored", (await Get(tree, "/regex/ignored")).Body);
    Equal(HttpStatusCode.NotFound, (await Get(tree, "/regex")).Status);
    tree.MapGet("/number/{id:int}", (int id) => id.ToString());
    Equal("abc", (await Get(tree, "/text/abc")).Body);
    Equal(HttpStatusCode.BadRequest, (await Get(tree, "/number/abc")).Status);
});
await Check("optional, default, and trailing omissions", async () =>
{
    var tree = new RouteTree();
    tree.MapGet("/hello/{name=world}", (string name) => name);
    tree.MapGet("/optional/{id?}", (int? id) => id?.ToString() ?? "none");
    tree.MapGet("/many/{a=A}/{b=B}", (string a, string b) => a + b);
    Equal("world", (await Get(tree, "/hello")).Body);
    Equal("none", (await Get(tree, "/optional")).Body);
    Equal("12", (await Get(tree, "/optional/12")).Body);
    Equal("AB", (await Get(tree, "/many")).Body);
    Equal("XB", (await Get(tree, "/many/X")).Body);
});
await Check("catch-all and encoded slash", async () =>
{
    var tree = new RouteTree();
    tree.MapGet("/files/{**path}", (string path = "") => path);
    Equal("a/b c", (await Get(tree, "/files/a/b%20c")).Body);
    Equal("", (await Get(tree, "/files")).Body);
    tree.MapGet("/one/{name}", (string name) => name);
    Equal("a/b", (await Get(tree, "/one/a%2Fb")).Body);
});
await Check("complex segments and optional extensions", async () =>
{
    var tree = new RouteTree();
    tree.MapGet("/files/{name}.{ext?}", (string name, string ext = "none") => name + ":" + ext);
    tree.MapGet("/v{version}/items/{id}", (int version, string id) => version + ":" + id);
    Equal("archive.tar:gz", (await Get(tree, "/files/archive.tar.gz")).Body);
    Equal("readme:md", (await Get(tree, "/files/readme.md")).Body);
    Equal("readme:none", (await Get(tree, "/files/readme")).Body);
    Equal("2:abc", (await Get(tree, "/v2/items/abc")).Body);
});
await Check("escaped braces", async () =>
{
    var tree = new RouteTree(); tree.MapGet("/literal/{{value}}", () => "yes");
    Equal("yes", (await Get(tree, "/literal/%7Bvalue%7D")).Body);
});
await Check("endpoint method selection and per-method parameter names", async () =>
{
    var tree = new RouteTree();
    tree.MapGet("/users/{name}", (string name) => name);
    tree.MapPost("/users/{id}", (string id) => id);
    Equal("Ada", (await Get(tree, "/users/Ada", "POST")).Body);
    using var request = new HttpRequestMessage(System.Net.Http.HttpMethod.Delete, "https://test/users/Ada");
    using var response = await tree.HandleAsync(request);
    Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    Equal("GET,HEAD,POST", string.Join(',', response.Content.Headers.Allow));
    Equal(HttpStatusCode.NotFound, (await Get(tree, "/other")).Status);
    Equal("", (await Get(tree, "/users/Ada", "HEAD")).Body);
});
await Check("duplicate routes and invalid templates rejected", () =>
{
    var tree = new RouteTree(); tree.MapGet("/a/{id}", (string id) => id);
    Throws(() => tree.MapGet("/a/{name:int}", (string name) => name));
    foreach (var template in new[] { "/{x}/{x}", "/{*x}/tail", "/{x?}/tail", "/{x", "/{x}{y}", "/{x?=a}", "/a//b" })
        Throws(() => new RouteTree().MapGet(template, () => ""));
    return Task.CompletedTask;
});
await Check("query binding, defaults, request/context/cancellation injection", async () =>
{
    var tree = new RouteTree();
    tree.MapGet("/query/{id}", (int id, string q = "default") => id + ":" + q);
    Equal("1:hello world", (await Get(tree, "/query/1?q=hello+world")).Body);
    Equal("1:default", (await Get(tree, "/query/1")).Body);
    tree.MapGet("/injected", (HttpRequestMessage request, RouteContext context, CancellationToken ct) =>
        ReferenceEquals(context.Request, request) && ct == context.CancellationToken ? "yes" : "no");
    Equal("yes", (await Get(tree, "/injected")).Body);
});
await Check("attribute discovery and authorization", async () =>
{
    var tree = new RouteTree(); tree.Map(new TestApi());
    Equal("open", (await Get(tree, "/open")).Body);
    Equal(HttpStatusCode.Unauthorized, (await Get(tree, "/protected")).Status);
    tree.AuthorizeAsync = _ => ValueTask.FromResult(true);
    Equal("protected", (await Get(tree, "/protected")).Body);
});
await Check("Task, ValueTask, JSON, and empty responses", async () =>
{
    var tree = new RouteTree();
    tree.MapGet("/task", async () => { await Task.Yield(); return "task"; });
    tree.MapGet("/value", () => ValueTask.FromResult("value"));
    tree.MapGet("/json", () => new { Name = "Ada" });
    tree.MapGet("/empty", () => { });
    tree.MapGet("/empty-task", async () => { await Task.Yield(); });
    Equal("task", (await Get(tree, "/task")).Body);
    Equal("value", (await Get(tree, "/value")).Body);
    Equal("{\"name\":\"Ada\"}", (await Get(tree, "/json")).Body);
    Equal(HttpStatusCode.NoContent, (await Get(tree, "/empty")).Status);
    Equal(HttpStatusCode.NoContent, (await Get(tree, "/empty-task")).Status);
});
await Check("binary typed HTTP adapter and portable JSON adapter", async () =>
{
    var tree = new RouteTree();
    tree.MapPost("/echo", (HttpRequestMessage request) => new HttpResponseMessage(HttpStatusCode.Created)
    {
        Content = new ByteArrayContent(request.Content!.ReadAsByteArrayAsync().Result)
    });
    var app = new WasmHttpApplication(tree);
    var typed = await app.HandleAsync(new WasmHttpRequest("POST", "https://test/echo", new(), [0, 255, 128]));
    Equal(201, typed.Status);
    Equal("AP+A", Convert.ToBase64String(typed.Body));
    var response = await app.HandleAsync("{\"method\":\"POST\",\"url\":\"https://test/echo\",\"headers\":{},\"bodyBase64\":\"AP+A\"}");
    using var json = JsonDocument.Parse(response);
    Equal(201, json.RootElement.GetProperty("status").GetInt32());
    Equal("AP+A", json.RootElement.GetProperty("bodyBase64").GetString());
    using var invalid = JsonDocument.Parse(await app.HandleAsync("invalid"));
    Equal(400, invalid.RootElement.GetProperty("status").GetInt32());
});
await Check("cancellation is respected", async () =>
{
    using var cts = new CancellationTokenSource(); cts.Cancel();
    try { await new RouteTree().HandleAsync(new(System.Net.Http.HttpMethod.Get, "https://test"), cts.Token); }
    catch (OperationCanceledException) { return; }
    throw new Exception("Expected cancellation");
});
Console.WriteLine($"{count} routing/ABI tests passed.");

public sealed class TestApi
{
    [WebApi(Route: "/open", RequireAuthorization: false)] public string Open() => "open";
    [WebApi(Route: "/protected")] public string Protected() => "protected";
}
