using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Omny.Core.Web;
using ApiHttpMethod = Omny.Core.Web.HttpMethod;

namespace Omny.Core.AspNet;

/// <summary>
/// Maps annotated API delegates to ASP.NET Core minimal API endpoints.
/// </summary>
public sealed class AspNetApiMapper(IEndpointRouteBuilder endpoints) : IApiMapper
{
    [RequiresUnreferencedCode("Legacy binding discovers endpoint parameters at runtime. Use MapOmnyApis with generated registrations.")]
    [RequiresDynamicCode("Legacy binding creates request delegates at runtime. Use MapOmnyApis with generated registrations.")]
    public void Map(Delegate handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        var attributes = handler.Method
            .GetCustomAttributes(typeof(WebApiAttribute), inherit: true)
            .Cast<WebApiAttribute>();

        foreach (var attribute in attributes)
        {
            const ApiHttpMethod supportedMethods = ApiHttpMethod.Get
                | ApiHttpMethod.Post
                | ApiHttpMethod.Put
                | ApiHttpMethod.Delete
                | ApiHttpMethod.Patch;

            if (attribute.Method == 0 || (attribute.Method & ~supportedMethods) != 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(attribute.Method),
                    attribute.Method,
                    "At least one supported HTTP method must be specified."
                );
            }

            var methods = Enum.GetValues<ApiHttpMethod>()
                .Where(method => attribute.Method.HasFlag(method))
                .Select(ToAspNetMethod)
                .ToArray();

#pragma warning disable RDG002 // This compatibility entry point accepts an arbitrary runtime delegate.
            var route = endpoints.MapMethods(attribute.Route, methods, handler);
#pragma warning restore RDG002
            if (attribute.RequireAuthorization)
            {
                route.RequireAuthorization();
            }
        }
    }

    private static string ToAspNetMethod(ApiHttpMethod method) => method switch
    {
        ApiHttpMethod.Get => Microsoft.AspNetCore.Http.HttpMethods.Get,
        ApiHttpMethod.Post => Microsoft.AspNetCore.Http.HttpMethods.Post,
        ApiHttpMethod.Put => Microsoft.AspNetCore.Http.HttpMethods.Put,
        ApiHttpMethod.Delete => Microsoft.AspNetCore.Http.HttpMethods.Delete,
        ApiHttpMethod.Patch => Microsoft.AspNetCore.Http.HttpMethods.Patch,
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, "Unsupported HTTP method.")
    };
}
