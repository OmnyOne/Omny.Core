using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Omny.Core.AspNet;

public sealed record OmnyRequestIdentity(string RequestId, string EventSourceId);

public static class OmnyRequestIdentityExtensions
{
    public static IApplicationBuilder UseOmnyRequestIdentity(this IApplicationBuilder app, bool lambdaWebAdapter = false) =>
        app.Use(async (context, next) =>
        {
            var requestId = Guid.NewGuid().ToString("N");
            var invocationId = lambdaWebAdapter ? ReadInvocationId(context.Request.Headers["x-amzn-lambda-context"]) : null;
            context.TraceIdentifier = requestId;
            context.Features.Set(new OmnyRequestIdentity(requestId, invocationId ?? requestId));
            context.Response.Headers["X-Request-ID"] = requestId;
            Activity.Current?.SetTag("omny.request.id", requestId);
            await next(context);
        });

    private static string? ReadInvocationId(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
            return null;
        try
        {
            using var context = JsonDocument.Parse(header);
            return context.RootElement.ValueKind == JsonValueKind.Object
                && context.RootElement.TryGetProperty("request_id", out var requestId)
                && requestId.ValueKind == JsonValueKind.String && Guid.TryParse(requestId.GetString(), out var id)
                ? id.ToString("D") : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
