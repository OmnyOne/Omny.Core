using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using Omny.Core.Routing;
using Omny.Core.WebAssembly;

namespace Omny.Core.Samples.WebAssembly;

/// <summary>Registers statically typed handlers so the sample can be trimmed and AOT compiled.</summary>
public static class SampleApplication
{
    public static WasmHttpApplication Create()
    {
        var routes = new RouteTree();
        var counter = 0;
        routes.MapHandler("/api/hello/{name=world}", ["GET"], context =>
            ValueTask.FromResult(Json(new Greeting($"Hello, {context.RouteValues["name"]}!", "componentize-dotnet"))));
        routes.MapHandler("/api/add/{a:int}/{b:int}", ["GET"], context =>
        {
            if (!int.TryParse(context.RouteValues["a"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var a)
                || !int.TryParse(context.RouteValues["b"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var b))
                return ValueTask.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
            return ValueTask.FromResult(Json(new Addition(a + b)));
        });
        routes.MapHandler("/api/greet/{name}", ["GET"], context =>
        {
            var query = context.Request.RequestUri!.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Split('=', 2)).FirstOrDefault(pair => Uri.UnescapeDataString(pair[0]) == "greeting");
            var greeting = query is { Length: 2 } ? Uri.UnescapeDataString(query[1].Replace('+', ' ')) : "Hello";
            return ValueTask.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{greeting}, {context.RouteValues["name"]}!", Encoding.UTF8, "text/plain")
            });
        });
        routes.MapHandler("/api/echo", ["POST"], async context =>
        {
            var request = context.Request;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(context.CancellationToken))
            };
            if (request.Content?.Headers.ContentType is { } contentType) response.Content.Headers.ContentType = contentType;
            if (request.Headers.TryGetValues("X-Request-Id", out var values)) response.Headers.TryAddWithoutValidation("X-Request-Id", values);
            return response;
        });
        routes.MapHandler("/api/files/{**path}", ["GET"], context =>
            ValueTask.FromResult(Json(new FilePath(context.RouteValues.GetValueOrDefault("path", "")))));
        routes.MapHandler("/api/counter", ["GET"], _ =>
            ValueTask.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new Counter(++counter), SampleJsonContext.Default.Counter)
            }));
        return new WasmHttpApplication(routes);
    }

    private static HttpResponseMessage Json(Greeting value) => new(HttpStatusCode.OK)
        { Content = JsonContent.Create(value, SampleJsonContext.Default.Greeting) };
    private static HttpResponseMessage Json(Addition value) => new(HttpStatusCode.OK)
        { Content = JsonContent.Create(value, SampleJsonContext.Default.Addition) };
    private static HttpResponseMessage Json(FilePath value) => new(HttpStatusCode.OK)
        { Content = JsonContent.Create(value, SampleJsonContext.Default.FilePath) };
}

internal sealed record Counter(int Value);
internal sealed record Greeting(string Message, string Runtime);
internal sealed record Addition(int Sum);
internal sealed record FilePath(string Path);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Counter))]
[JsonSerializable(typeof(Greeting))]
[JsonSerializable(typeof(Addition))]
[JsonSerializable(typeof(FilePath))]
internal partial class SampleJsonContext : JsonSerializerContext;
