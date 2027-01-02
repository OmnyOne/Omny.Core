using Omny.Core.Payments;
using Omny.Core.Payments.Server;

/// <summary>
/// What the adapter relies on from PayPal, short of a buyer approving. It runs against the emulator, and against the
/// sandbox when credentials are given, so that the emulator cannot drift unnoticed on these points.
/// </summary>
internal static class ProviderContract
{
    public static async Task RunAsync(IPaymentProvider provider, ProviderAccount account, string name)
    {
        await provider.VerifyAccountAsync(account, default);
        await Check.ThrowsAsync<PaymentProviderException>(
            () => provider.VerifyAccountAsync(account with { ClientSecret = "wrong" }, default), "a wrong secret was accepted");

        var id = Guid.NewGuid();
        var request = new ProviderOrderRequest(id, "tenant|" + id, "Contract check", new Money(1.50m, "USD"),
            "https://example.com/return", "https://example.com/cancel");
        var order = await provider.CreateOrderAsync(account, request, default);
        Check.That(order.State == ProviderOrderState.AwaitingPayer && order.ApprovalUrl is not null, "a new order was not awaiting its payer");
        var again = await provider.CreateOrderAsync(account, request, default);
        Check.That(again.OrderId == order.OrderId, "repeating a create made a second order");
        var read = await provider.GetOrderAsync(account, order.OrderId, default);
        Check.That(read.State == ProviderOrderState.AwaitingPayer && read.CaptureId is null, "the order could not be read back");
        var early = await Check.ThrowsAsync<PaymentProviderException>(
            () => provider.CaptureOrderAsync(account, order.OrderId, id.ToString("D"), default), "an unapproved order was captured");
        Check.That(early.Code == "ORDER_NOT_APPROVED" && !early.Declined, $"unexpected capture error {early.Code}");

        var forged = await provider.ReadEventAsync(account with { WebhookId = account.WebhookId.Length > 0 ? account.WebhookId : "WEBHOOK" },
            header => header == "PayPal-Cert-Url" ? "https://api.sandbox.paypal.com/v1/notifications/certs/CERT-1"
                : header == "PayPal-Auth-Algo" ? "SHA256withRSA"
                : header == "PayPal-Transmission-Time" ? "2026-01-01T00:00:00Z" : "forged",
            """{"id":"WH-1","event_type":"PAYMENT.CAPTURE.COMPLETED","resource":{}}""", default);
        Check.That(forged is null, "a forged notification was accepted");
        Check.Pass("provider contract: " + name);
    }
}
