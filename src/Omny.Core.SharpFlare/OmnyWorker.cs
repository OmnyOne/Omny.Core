using Omny.Core.Web;
using global::SharpFlare;

namespace Omny.Core.SharpFlare;

/// <summary>Composes portable endpoints for one Worker request.</summary>
public static class OmnyWorker
{
    public static async Task<CfResponse> RunAsync(CfRequest request, CfEnv environment, CfExecutionContext context,
        Action<IHttpEndpoints> configure, Func<ApiRequest, CancellationToken, ValueTask<bool>>? authorize = null)
    {
        var router = new CfRouter();
        var requestId = Guid.NewGuid().ToString("N");
        configure(new WorkerEndpoints(router, authorize, requestId));
        return (await router.RunAsync(request, environment, context)).WithHeader("X-Request-ID", requestId);
    }
}
