using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Omny.Core.Web;
using HttpMethod = Omny.Core.Web.HttpMethod;

namespace Omny.Core.AspNet;

public delegate ValueTask<bool> ApiAuthorization(ApiRequest request, CancellationToken cancellationToken);

public static class OmnyEndpoints
{
    public static IHttpEndpoints MapOmnyApis(this IEndpointRouteBuilder endpoints, ApiAuthorization? authorize = null) =>
        new AspNetEndpoints(endpoints, authorize);

    private sealed class AspNetEndpoints(IEndpointRouteBuilder endpoints, ApiAuthorization? authorize) : IHttpEndpoints
    {
        public void Map(string pattern, HttpMethod methods, bool requireAuthorization, ApiHandler handler)
        {
            // The RequestDelegate overload bypasses reflective Minimal API parameter binding.
            endpoints.MapMethods(pattern, ApiMethods.Names(methods), (RequestDelegate)(async context =>
            {
                var request = context.Request;
                var cancellationToken = context.RequestAborted;
                var values = request.RouteValues.ToDictionary(
                    entry => entry.Key, entry => entry.Value?.ToString() ?? "", StringComparer.Ordinal);
                var input = new ApiRequest(request.Host.Host, request.Path.Value ?? "/", request.QueryString.Value ?? "",
                    request.Headers.Authorization.ToString(), "", values)
                {
                    RequestId = context.TraceIdentifier,
                    EventSourceId = context.Features.Get<OmnyRequestIdentity>()?.EventSourceId ?? context.TraceIdentifier
                };
                if (requireAuthorization && (authorize is null || !await authorize(input, cancellationToken)))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    context.Response.Headers.WWWAuthenticate = "Bearer";
                    return;
                }

                using var reader = new StreamReader(request.Body, leaveOpen: true);
                var response = await handler(input with { Body = await reader.ReadToEndAsync(cancellationToken) }, cancellationToken);
                context.Response.StatusCode = response.Status;
                context.Response.ContentType = response.ContentType;
                if (response.Status is not (204 or 304) && !HttpMethods.IsHead(request.Method))
                    await context.Response.WriteAsync(response.Body, cancellationToken);
            }));
        }
    }
}
