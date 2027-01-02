using System.Text.Json;
using Omny.Core.Tenancy;
using Omny.Core.Web;
using HttpMethod = Omny.Core.Web.HttpMethod;

namespace Omny.Core.Payments.Server;

/// <summary>
/// Maps the payment routes. Applications start checkouts from their own routes, because only they know the price.
/// </summary>
public sealed class PaymentEndpoints(PaymentService payments, PaymentAccounts accounts, IPaymentAccess access,
    ITenantDirectory tenants)
{
    public void Map(IHttpEndpoints endpoints, string basePath = "/api/payments")
    {
        endpoints.Map(basePath + "/account", HttpMethod.Get, true, (request, token) => Run(async () =>
            await ManagesAsync(request, token)
                ? Json(await accounts.ViewAsync(request.Identity!.Tenant, token), PaymentJson.Default.PaymentAccountView)
                : Forbidden()));
        endpoints.Map(basePath + "/account", HttpMethod.Put, true, (request, token) => Run(async () =>
        {
            if (!await ManagesAsync(request, token)) return Forbidden();
            if (!ApiParameters.TryReadJson(request.Body, PaymentJson.Default.SavePaymentAccountRequest, out var input))
                return Error(400, "Invalid payment account.");
            return Json(await accounts.SaveAsync(request.Identity!.Tenant, input!, request.Identity.Subject.Subject, token),
                PaymentJson.Default.PaymentAccountView);
        }));
        endpoints.Map(basePath + "/account", HttpMethod.Delete, true, (request, token) => Run(async () =>
        {
            if (!await ManagesAsync(request, token)) return Forbidden();
            await accounts.RemoveAsync(request.Identity!.Tenant, token);
            return new ApiResponse(204, "");
        }));

        endpoints.Map(basePath + "/mine", HttpMethod.Get, true, (request, token) => Run(async () =>
            await PayerAsync(request, token) is { } payer
                ? List(await payments.ListAsync(request.Identity!.Tenant, PaymentMerchant.Tenant, payer, token))
                : Forbidden()));
        endpoints.Map(basePath, HttpMethod.Get, true, (request, token) => Run(async () =>
            request.Identity is { } identity && await access.CanViewAllAsync(request, token)
                ? List(await payments.ListAsync(identity.Tenant, PaymentMerchant.Tenant, null, token))
                : Forbidden()));
        endpoints.Map(basePath + "/{paymentId:guid}", HttpMethod.Get, true, (request, token) => Run(async () =>
            await OwnAsync(request, token) is { } payment ? Json(payment, PaymentJson.Default.PaymentView) : NotFound()));
        endpoints.Map(basePath + "/{paymentId:guid}/complete", HttpMethod.Post, true, (request, token) => Run(async () =>
            await OwnAsync(request, token) is { } payment
                ? Json(await payments.CompleteAsync(request.Identity!.Tenant, payment.Id, token), PaymentJson.Default.PaymentView)
                : NotFound()));
        endpoints.Map(basePath + "/{paymentId:guid}/cancel", HttpMethod.Post, true, (request, token) => Run(async () =>
            await OwnAsync(request, token) is { } payment
                ? Json(await payments.CancelAsync(request.Identity!.Tenant, payment.Id, token), PaymentJson.Default.PaymentView)
                : NotFound()));

        // Providers send these without a session. The signature is checked instead.
        foreach (var (path, merchant) in new[] { ("", PaymentMerchant.Tenant), ("/platform", PaymentMerchant.Platform) })
            endpoints.Map(basePath + "/webhooks/{provider}" + path, HttpMethod.Post, false, (request, token) => Run(async () =>
            {
                if (await tenants.FindAsync(request.Host, token) is not { } tenant || !request.RouteValues.TryGetValue("provider", out var provider)
                    || request.Body.Length > 256 * 1024) return NotFound();
                return await payments.HandleEventAsync(tenant, merchant, provider, request.Header, request.Body, token)
                    ? new ApiResponse(204, "")
                    : Error(400, "The notification could not be verified.");
            }));
    }

    private async ValueTask<bool> ManagesAsync(ApiRequest request, CancellationToken cancellationToken) =>
        request.Identity is not null && await access.CanManageAccountAsync(request, cancellationToken);

    private async ValueTask<string?> PayerAsync(ApiRequest request, CancellationToken cancellationToken) =>
        request.Identity is null ? null : await access.PayerIdAsync(request, cancellationToken);

    /// <summary>The payment in the route, when it is the caller's or the caller may see every payment.</summary>
    private async ValueTask<PaymentView?> OwnAsync(ApiRequest request, CancellationToken cancellationToken)
    {
        if (request.Identity is not { } identity
            || !Guid.TryParse(request.RouteValues.GetValueOrDefault("paymentId"), out var id)
            || await payments.FindAsync(identity.Tenant, id, cancellationToken) is not { } payment) return null;
        return await access.PayerIdAsync(request, cancellationToken) == payment.PayerId
            || await access.CanViewAllAsync(request, cancellationToken) ? payment : null;
    }

    private static async ValueTask<ApiResponse> Run(Func<ValueTask<ApiResponse>> work)
    {
        try { return await work(); }
        catch (PaymentRuleException exception) { return Error(exception.Status, exception.Message); }
        catch (PaymentProviderException exception) { return Error(502, exception.Message); }
    }

    private static ApiResponse Json<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) =>
        ApiResponse.Json(JsonSerializer.Serialize(value, type)) with { CacheControl = "no-store" };

    private static ApiResponse List(IReadOnlyList<PaymentView> items) => Json(items, PaymentJson.Default.IReadOnlyListPaymentView);

    private static ApiResponse Error(int status, string message) =>
        ApiResponse.Json(JsonSerializer.Serialize(new PaymentError(message), PaymentJson.Default.PaymentError), status);

    private static ApiResponse Forbidden() => Error(403, "Payment permission required.");

    private static ApiResponse NotFound() => Error(404, "Payment not found.");
}
