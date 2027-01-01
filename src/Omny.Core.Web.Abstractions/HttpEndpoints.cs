using Omny.Core.Tenancy;

namespace Omny.Core.Web;

public sealed record ApiTenantIdentity(Tenant Tenant, TenantSubject Subject);

public sealed record ApiRequest(
    string Host, string Path, string Query, string? Authorization, string Body,
    IReadOnlyDictionary<string, string> RouteValues)
{
    public Func<string, string?> Header { get; init; } = static _ => null;
    public Tenant? Tenant { get; init; }
    public ApiTenantIdentity? Identity { get; init; }
    public string? UserId { get; init; }
    public string RequestId { get; init; } = "";
    public string EventSourceId { get; init; } = "";
}

public sealed record ApiResponse(int Status, string Body, string ContentType = "text/plain; charset=utf-8")
{
    public string? CacheControl { get; init; }
    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    public static ApiResponse Json(string json, int status = 200) => new(status, json, "application/json");
}

public delegate ValueTask<ApiResponse> ApiHandler(ApiRequest request, CancellationToken cancellationToken);

public interface IHttpEndpoints
{
    void Map(string pattern, HttpMethod methods, bool requireAuthorization, ApiHandler handler);
}

public static class ApiMethods
{
    public static IEnumerable<string> Names(HttpMethod methods)
    {
        if (methods.HasFlag(HttpMethod.Get)) yield return "GET";
        if (methods.HasFlag(HttpMethod.Post)) yield return "POST";
        if (methods.HasFlag(HttpMethod.Put)) yield return "PUT";
        if (methods.HasFlag(HttpMethod.Delete)) yield return "DELETE";
        if (methods.HasFlag(HttpMethod.Patch)) yield return "PATCH";
    }
}
