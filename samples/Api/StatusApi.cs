using Omny.Core.Web;

namespace Omny.Sample.Api;

public static class StatusApi
{
    [WebApi(Route: "/api/status", RequireAuthorization: false)]
    public static ValueTask<ApiResponse> Status(ApiRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(ApiResponse.Json("""{"status":"ok"}"""));
}
