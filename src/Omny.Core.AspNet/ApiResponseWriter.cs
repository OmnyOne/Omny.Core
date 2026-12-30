using Microsoft.AspNetCore.Http;
using Omny.Core.Web;

namespace Omny.Core.AspNet;

public static class ApiResponseWriter
{
    public static async ValueTask WriteAsync(HttpResponse output, ApiResponse response,
        CancellationToken cancellationToken, bool isHead = false)
    {
        output.StatusCode = response.Status;
        output.ContentType = response.ContentType;
        if (response.Headers is { } headers)
            foreach (var (name, value) in headers)
                output.Headers[name] = value;
        if (response.CacheControl is { } cacheControl)
            output.Headers.CacheControl = cacheControl;
        if (response.Status is not (204 or 304) && !isHead)
            await output.WriteAsync(response.Body, cancellationToken);
    }
}
