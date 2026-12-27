using Omny.Core.Samples.WebAssembly;
using Omny.Core.WebAssembly;

namespace LibraryWorld.wit.Exports.omny.core.v0_1_0;

/// <summary>Implements the generated WIT export. Application state lives for the component instance.</summary>
public sealed class HttpApiExportsImpl : IHttpApiExports
{
    private static readonly WasmHttpApplication application = SampleApplication.Create();

    public static IHttpApiExports.HttpResponse Handle(IHttpApiExports.HttpRequest request)
    {
        try
        {
            var headers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in request.headers)
                headers[header.name] = headers.TryGetValue(header.name, out var existing)
                    ? [.. existing, .. header.values] : header.values.ToArray();
            var pending = application.HandleAsync(new WasmHttpRequest(request.method, request.url, headers, request.body));
            if (!pending.IsCompleted)
                return Error(501, "This export requires synchronously completing handlers.");
            var response = pending.GetAwaiter().GetResult();
            return new((ushort)response.Status,
                response.Headers.Select(h => new IHttpApiExports.Header(h.Key, [.. h.Value])).ToList(), response.Body);
        }
        catch (Exception)
        {
            // Managed exceptions must not escape an UnmanagedCallersOnly entry point.
            return Error(500, "Internal server error");
        }
    }

    private static IHttpApiExports.HttpResponse Error(ushort status, string message) => new(status,
        [new("Content-Type", ["text/plain; charset=utf-8"])], System.Text.Encoding.UTF8.GetBytes(message));
}
