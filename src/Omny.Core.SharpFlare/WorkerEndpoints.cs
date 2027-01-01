using Omny.Core.Tenancy;
using Omny.Core.Web;
using global::SharpFlare;
using HttpMethod = Omny.Core.Web.HttpMethod;

namespace Omny.Core.SharpFlare;

public sealed class WorkerEndpoints(CfRouter router,
    Func<ApiRequest, CancellationToken, ValueTask<bool>>? authorize = null, string? requestId = null) : IHttpEndpoints
{
    public void Map(string pattern, HttpMethod methods, bool requireAuthorization, ApiHandler handler)
    {
        foreach (var method in ApiMethods.Names(methods))
            router.On(method, pattern, async context =>
            {
                var request = context.Request;
                var uri = request.Uri;
                var input = new ApiRequest(uri.Host, request.Path, uri.Query, request.Headers.Get("Authorization"),
                    "", context.Params)
                {
                    Header = name => request.Headers.Get(name),
                    RequestId = requestId ?? Guid.NewGuid().ToString("N")
                };
                input = input with { EventSourceId = input.RequestId };
                if (requireAuthorization && (authorize is null || !await authorize(input, CancellationToken.None)))
                    return CfResponse.Unauthorized().WithHeader("WWW-Authenticate", "Bearer")
                        .WithHeader("X-Request-ID", input.RequestId);

                if (request.Method != "GET" && request.Method != "HEAD")
                    input = input with { Body = await request.TextAsync() };
                var response = await handler(input, CancellationToken.None);
                var output = (response.Status is 204 or 304
                    ? CfResponse.Empty(response.Status)
                    : CfResponse.Text(response.Body, response.Status, response.ContentType));
                if (response.Headers is { } headers)
                    foreach (var (name, value) in headers)
                        output = output.WithHeader(name, value);
                output = output.WithHeader("X-Request-ID", input.RequestId);
                return response.CacheControl is { } cacheControl ? output.WithHeader("Cache-Control", cacheControl) : output;
            });
    }

    public static TenantDatabases PostgresConnections(CfEnv env, string? hyperdriveBinding = null,
        TenantDatabaseLookup? lookup = null)
    {
        if (hyperdriveBinding is null)
            return new TenantDatabases(env.TryGetSecret("OMNY_DATABASE_URL") ?? env.GetVar("OMNY_DATABASE_URL"), lookup);

        using var hyperdrive = env.GetHyperdrive(hyperdriveBinding);
        return new TenantDatabases(hyperdrive.ConnectionString, lookup);
    }
}
