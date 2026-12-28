using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Omny.Core.Web;
using HttpMethod = Omny.Core.Web.HttpMethod;

namespace Omny.Core.AspNet;

public delegate ValueTask<string?> ApiAuthentication(ApiRequest request, CancellationToken cancellationToken);

public delegate ValueTask<ApiTenantIdentity?> ApiTenantAuthentication(ApiRequest request, CancellationToken cancellationToken);

public delegate ValueTask<bool> ApiAuthorization(ApiRequest request, CancellationToken cancellationToken);

public static class OmnyEndpoints
{
    public static IHttpEndpoints MapOmnyApis(this IEndpointRouteBuilder endpoints, ApiAuthorization? authorize = null,
        ApiAuthentication? authenticate = null, ApiTenantAuthentication? authenticateTenant = null) =>
        new AspNetEndpoints(endpoints, authorize, authenticate, authenticateTenant);

    private sealed class AspNetEndpoints(IEndpointRouteBuilder endpoints, ApiAuthorization? authorize,
        ApiAuthentication? authenticate, ApiTenantAuthentication? authenticateTenant) : IHttpEndpointMetadata
    {
        public void Map(string pattern, HttpMethod methods, bool requireAuthorization, ApiHandler handler)
            => Map(pattern, methods, requireAuthorization, handler, metadata: null);

        public void Map(string pattern, HttpMethod methods, bool requireAuthorization, ApiHandler handler, ApiOperation? metadata)
        {
            // The RequestDelegate overload bypasses reflective Minimal API parameter binding.
            RequestDelegate invoke = async context =>
            {
                var request = context.Request;
                var cancellationToken = context.RequestAborted;
                var values = request.RouteValues.ToDictionary(
                    entry => entry.Key, entry => entry.Value?.ToString() ?? "", StringComparer.Ordinal);
                var input = new ApiRequest(request.Host.Host, request.Path.Value ?? "/", request.QueryString.Value ?? "",
                    request.Headers.Authorization.ToString(), "", values)
                {
                    Header = name => request.Headers.TryGetValue(name, out var header) ? header.ToString() : null,
                    RequestId = context.TraceIdentifier,
                    EventSourceId = context.Features.Get<OmnyRequestIdentity>()?.EventSourceId ?? context.TraceIdentifier
                };
                if (requireAuthorization)
                {
                    var identity = authenticateTenant is null ? null : await authenticateTenant(input, cancellationToken);
                    var subject = identity?.Subject.Subject ?? (authenticate is null ? null : await authenticate(input, cancellationToken));
                    if (subject is null && (authorize is null || !await authorize(input, cancellationToken)))
                    {
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        context.Response.Headers.WWWAuthenticate = "Bearer";
                        return;
                    }
                    input = input with { UserId = subject, Identity = identity };
                }

                using var reader = new StreamReader(request.Body, leaveOpen: true);
                var response = await handler(input with { Body = await reader.ReadToEndAsync(cancellationToken) }, cancellationToken);
                context.Response.StatusCode = response.Status;
                context.Response.ContentType = response.ContentType;
                if (response.CacheControl is { } cacheControl)
                    context.Response.Headers.CacheControl = cacheControl;
                if (response.Status is not (204 or 304) && !HttpMethods.IsHead(request.Method))
                    await context.Response.WriteAsync(response.Body, cancellationToken);
            };
            // ApiExplorer recognizes MethodInfo metadata on RequestDelegate routes.
            var endpoint = endpoints.MapMethods(pattern, ApiMethods.Names(methods), invoke).WithMetadata(invoke.Method);
            if (metadata is not null)
            {
                endpoint.WithMetadata(metadata);
                if (metadata.Title is { } title)
                    endpoint.WithSummary(title);
                if (metadata.Description is { } description)
                    endpoint.WithDescription(description);
            }
        }
    }
}
