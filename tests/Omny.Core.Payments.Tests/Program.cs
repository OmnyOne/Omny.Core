using System.Text.Json;
using Omny.Core.Payments;
using Omny.Core.Payments.Server;
using Omny.Core.Payments.Testing;
using Omny.Core.Sql;
using Omny.Core.Tenancy;
using Omny.Core.Web;
using HttpMethod = Omny.Core.Web.HttpMethod;

var database = Environment.GetEnvironmentVariable("OMNY_TEST_DATABASE")
    ?? throw new InvalidOperationException("Set OMNY_TEST_DATABASE to a disposable PostgreSQL connection string.");
var home = Fixture.First;

await ProviderContract.RunAsync(
    new PayPalProvider(new HttpClient(new PayPalEmulator()), new PayPalOptions(new Uri("http://127.0.0.1:5091"))),
    new("paypal", "sandbox", "emulator-contract", PayPalEmulator.ClientSecret, Fixture.WebhookId), "emulator");
if (Environment.GetEnvironmentVariable("PAYPAL_SANDBOX_CLIENT_ID") is { Length: > 0 } sandboxId)
    await ProviderContract.RunAsync(new PayPalProvider(new HttpClient()), new("paypal", "sandbox", sandboxId,
        Environment.GetEnvironmentVariable("PAYPAL_SANDBOX_CLIENT_SECRET") ?? "",
        Environment.GetEnvironmentVariable("PAYPAL_SANDBOX_WEBHOOK_ID") ?? ""), "PayPal sandbox");
else
    Console.WriteLine("SKIP provider contract: PayPal sandbox (set PAYPAL_SANDBOX_CLIENT_ID and PAYPAL_SANDBOX_CLIENT_SECRET)");

Check.That(new Money(10m, "USD").IsPayable && !new Money(10.005m, "USD").IsPayable && !new Money(0, "USD").IsPayable
    && !new Money(10.5m, "JPY").IsPayable && new Money(10m, "JPY").Format() == "10" && !new Money(1, "usd").IsPayable,
    "currency rules are wrong");
Check.That(Throws<ArgumentException>(() => new PayPalProvider(new HttpClient(), new PayPalOptions(new Uri("https://evil.example")))),
    "a remote API override was accepted");
Check.Pass("money and configuration rules");

var sent = new Recorder();
var browser = new PaymentClient(new HttpClient(sent) { BaseAddress = Fixture.Origin });
await Check.ThrowsAsync<PaymentRequestException>(() => browser.CompleteAsync(Guid.NewGuid()), "a failure was accepted");
await Check.ThrowsAsync<PaymentRequestException>(() => browser.CancelAsync(Guid.NewGuid()), "a failure was accepted");
await Check.ThrowsAsync<PaymentRequestException>(() => browser.RemoveAccountAsync(), "a failure was accepted");
await Check.ThrowsAsync<PaymentRequestException>(() => browser.SaveAccountAsync(Fixture.Account("emulator-a")), "a failure was accepted");
Check.That(sent.Protected.Count == 4 && sent.Protected.All(item => item), "a change was sent without the CSRF header");
Check.Pass("browser client protects its changes");

await using (var f = await Fixture.CreateAsync(database))
{
    var view = await f.Accounts.ViewAsync(home);
    Check.That(view is { Configured: true, Currency: "CAD", ClientId: "emulator-tenant-a", Environment: "sandbox" }
        && view.Environments.SequenceEqual(["sandbox"]), "the saved account was not shown");
    Check.That(!JsonSerializer.Serialize(view, PaymentJson.Default.PaymentAccountView).Contains(PayPalEmulator.ClientSecret),
        "the account view exposed the secret");
    var stored = (await f.Sql.QueryAsync(home, new SqlStatement(
        "SELECT client_secret_protected FROM omny_payment_accounts WHERE tenant_id = 'tenant-a'"), row => row.GetString(0))).Single();
    Check.That(!stored.Contains(PayPalEmulator.ClientSecret), "the secret was stored readable");
    await f.Accounts.SaveAsync(home, Fixture.Account("emulator-tenant-a", secret: null), "owner");
    Check.That((await f.Accounts.FindAsync(home, PaymentMerchant.Tenant))!.Account.ClientSecret == PayPalEmulator.ClientSecret,
        "an empty secret did not keep the stored one");
    Check.That((await Check.ThrowsAsync<PaymentRuleException>(
        () => f.Accounts.SaveAsync(home, Fixture.Account("emulator-other", secret: null), "owner").AsTask(),
        "a secret was reused for another client ID")).Status == 400, "unexpected status");
    Check.That((await Check.ThrowsAsync<PaymentRuleException>(
        () => f.Accounts.SaveAsync(home, Fixture.Account("emulator-tenant-a", "wrong"), "owner").AsTask(),
        "wrong credentials were saved")).Status == 422, "unexpected status");
    await Check.ThrowsAsync<PaymentRuleException>(
        () => f.Accounts.SaveAsync(home, Fixture.Account("emulator-tenant-a") with { Environment = "live" }, "owner").AsTask(),
        "the live environment was accepted without permission");
    Check.That((await Check.ThrowsAsync<PaymentRuleException>(
        () => f.Accounts.SaveAsync(Fixture.Closed, Fixture.Account("emulator-c"), "owner").AsTask(),
        "a tenant without the policy saved an account")).Status == 403, "unexpected status");
    await f.Sql.ExecuteAsync(home, new SqlStatement("""
        UPDATE omny_payment_accounts SET client_secret_protected = @secret WHERE tenant_id = 'tenant-b'
        """, new SqlParameter("secret", stored)));
    await Check.ThrowsAsync<PaymentRuleException>(() => f.Accounts.FindAsync(Fixture.Other, PaymentMerchant.Tenant).AsTask(),
        "a secret copied from another tenant was decrypted");
    Check.Pass("tenant accounts: policy, verification, and encrypted write-only secrets");
}

await using (var f = await Fixture.CreateAsync(database))
{
    var checkout = await f.StartAsync("seat-1");
    Check.That(checkout.ApprovalUrl.StartsWith(f.Emulator.BaseAddress.AbsoluteUri, StringComparison.Ordinal), "no approval address");
    Check.That((await f.Payments.CompleteAsync(home, checkout.PaymentId)).Status == "pending" && f.Emulator.Captures == 0,
        "an unapproved payment was completed");
    f.Emulator.Approve(await f.OrderAsync(checkout.PaymentId));
    var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => f.Payments.CompleteAsync(home, checkout.PaymentId).AsTask()));
    Check.That(results.All(item => item.Status is "completed" or "capturing"), "concurrent completion failed");
    var done = await f.Payments.CompleteAsync(home, checkout.PaymentId);
    Check.That(done is { Status: "completed", ProviderCaptureId: not null, Issue: null } && f.Emulator.Captures == 1
        && await f.TicketsAsync(checkout.PaymentId) == 1, "a payment was not applied exactly once");
    Check.That((await Check.ThrowsAsync<PaymentRuleException>(() => f.StartAsync("seat-1"), "the same thing was sold twice")).Status == 409,
        "unexpected status");
    Check.That(await f.Payments.FindAsync(Fixture.Other, checkout.PaymentId) is null
        && (await f.Payments.ListAsync(Fixture.Other, PaymentMerchant.Tenant)).Count == 0
        && (await f.Payments.ListAsync(home, PaymentMerchant.Tenant, "user-1")).Count == 1
        && (await f.Payments.ListAsync(home, PaymentMerchant.Tenant, "user-2")).Count == 0, "payments leaked between scopes");

    var first = await f.StartAsync("seat-2");
    var second = await f.StartAsync("seat-2");
    f.Emulator.Approve(await f.OrderAsync(first.PaymentId));
    f.Emulator.Approve(await f.OrderAsync(second.PaymentId));
    await Task.WhenAll(f.Payments.CompleteAsync(home, first.PaymentId).AsTask(), f.Payments.CompleteAsync(home, second.PaymentId).AsTask());
    string[] both = [(await f.ViewAsync(first.PaymentId)).Status, (await f.ViewAsync(second.PaymentId)).Status];
    Check.That(both.Order().SequenceEqual(["completed", "failed"]) && f.Emulator.Captures == 2, "both checkouts took money");
    Check.Pass("capture happens once per payment and once per purchase");
}

await using (var f = await Fixture.CreateAsync(database))
{
    var lost = await f.StartAsync("seat-1");
    f.Emulator.Approve(await f.OrderAsync(lost.PaymentId));
    f.Emulator.LoseCaptureResponses = 1;
    await Check.ThrowsAsync<PaymentProviderException>(() => f.Payments.CompleteAsync(home, lost.PaymentId).AsTask(), "no failure");
    Check.That((await f.ViewAsync(lost.PaymentId)).Status == "capturing", "an unknown result was not left open");
    await Check.ThrowsAsync<PaymentRuleException>(() => f.StartAsync("seat-1"), "a second payment started during capture");
    Check.That((await f.Payments.CompleteAsync(home, lost.PaymentId)).Status == "completed" && f.Emulator.Captures == 1
        && await f.TicketsAsync(lost.PaymentId) == 1, "a lost capture response was not recovered");

    var failing = await f.StartAsync("seat-2");
    f.Emulator.Approve(await f.OrderAsync(failing.PaymentId));
    f.Tickets.Failures = 1;
    await Check.ThrowsAsync<IOException>(() => f.Payments.CompleteAsync(home, failing.PaymentId).AsTask(), "no failure");
    Check.That((await f.ViewAsync(failing.PaymentId)).Status == "capturing" && await f.TicketsAsync(failing.PaymentId) == 0,
        "a failed handler left partial data");
    Check.That((await f.Payments.CompleteAsync(home, failing.PaymentId)).Status == "completed"
        && await f.TicketsAsync(failing.PaymentId) == 1, "the handler was not retried");

    var declined = await f.StartAsync("seat-3");
    f.Emulator.ApproveWithDeclinedFunding(await f.OrderAsync(declined.PaymentId));
    var result = await f.Payments.CompleteAsync(home, declined.PaymentId);
    Check.That(result is { Status: "failed", Issue: not null } && await f.TicketsAsync(declined.PaymentId) == 0, "a decline was not recorded");
    await f.StartAsync("seat-3");

    var gone = await f.StartAsync("seat-4");
    f.Emulator.Approve(await f.OrderAsync(gone.PaymentId));
    f.Tickets.Refusal = "The seat is no longer available.";
    var before = f.Emulator.Captures;
    result = await f.Payments.CompleteAsync(home, gone.PaymentId);
    Check.That(result.Status == "failed" && result.Issue!.Contains("No money was taken") && f.Emulator.Captures == before,
        "money was taken for something unavailable");
    f.Tickets.Refusal = null;

    var left = await f.StartAsync("seat-5");
    Check.That((await f.Payments.CancelAsync(home, left.PaymentId)).Status == "cancelled", "not cancelled");
    Check.That((await f.Payments.CancelAsync(home, lost.PaymentId)).Status == "completed", "a paid payment was cancelled");
    Check.Pass("lost responses, handler failures, declines, unavailability, and cancellation");
}

await using (var f = await Fixture.CreateAsync(database))
{
    var checkout = await f.StartAsync("seat-1");
    var order = await f.OrderAsync(checkout.PaymentId);
    f.Emulator.Approve(order);
    var approved = f.Emulator.Notify(order, "CHECKOUT.ORDER.APPROVED", Fixture.WebhookId);
    Check.That(!await f.DeliverAsync(approved with { Body = approved.Body.Replace("25.00", "1.00") })
        && !await f.DeliverAsync(f.Emulator.Notify(order, "CHECKOUT.ORDER.APPROVED", "another-webhook"))
        && (await f.ViewAsync(checkout.PaymentId)).Status == "pending", "an unverified notification was applied");
    Check.That(await f.DeliverAsync(approved, Fixture.Other) && (await f.ViewAsync(checkout.PaymentId)).Status == "pending",
        "another tenant's host applied a tenant notification");
    // The payer closed the browser after approving.
    Check.That(await f.DeliverAsync(approved) && await f.DeliverAsync(approved)
        && (await f.ViewAsync(checkout.PaymentId)).Status == "completed" && f.Emulator.Captures == 1
        && await f.TicketsAsync(checkout.PaymentId) == 1, "an approval notification did not complete the payment once");
    Check.That(await f.DeliverAsync(f.Emulator.Notify(order, "PAYMENT.CAPTURE.COMPLETED", Fixture.WebhookId))
        && await f.TicketsAsync(checkout.PaymentId) == 1, "a capture notification applied the payment again");

    var part = f.Emulator.Notify(order, "PAYMENT.CAPTURE.REFUNDED", Fixture.WebhookId, refundAmount: 10m);
    Check.That(await f.DeliverAsync(part) && await f.DeliverAsync(part), "a partial refund was refused");
    var view = await f.ViewAsync(checkout.PaymentId);
    Check.That(view.Status == "completed" && view.Issue!.Contains("10.00 CAD") && await f.TicketsAsync(checkout.PaymentId) == 1,
        "a partial refund withdrew the purchase");
    Check.That(await f.DeliverAsync(f.Emulator.Notify(order, "PAYMENT.CAPTURE.REFUNDED", Fixture.WebhookId, refundAmount: 15m))
        && (await f.ViewAsync(checkout.PaymentId)).Status == "refunded" && await f.TicketsAsync(checkout.PaymentId) == 0,
        "refunds adding to the whole amount did not withdraw the purchase");
    Check.That(await f.DeliverAsync(f.Emulator.Notify(order, "PAYMENT.CAPTURE.COMPLETED", Fixture.WebhookId))
        && (await f.ViewAsync(checkout.PaymentId)).Status == "refunded" && await f.TicketsAsync(checkout.PaymentId) == 0,
        "a late notification undid a refund");
    await f.StartAsync("seat-1");

    var platform = await f.StartAsync("subscription-1", merchant: PaymentMerchant.Platform);
    var platformOrder = await f.OrderAsync(platform.PaymentId);
    f.Emulator.Approve(platformOrder);
    Check.That(await f.DeliverAsync(f.Emulator.Notify(platformOrder, "CHECKOUT.ORDER.APPROVED", Fixture.WebhookId),
        Fixture.Other, PaymentMerchant.Platform) && (await f.ViewAsync(platform.PaymentId)).Status == "completed",
        "a platform notification on another host was not applied");
    Check.That((await f.Payments.ListAsync(home, PaymentMerchant.Platform)).Count == 1
        && (await f.Payments.ListAsync(home, PaymentMerchant.Tenant)).All(item => item.Id != platform.PaymentId),
        "platform and tenant payments were mixed");
    Check.That(await f.DeliverAsync(f.Emulator.Notify(platformOrder, "PAYMENT.CAPTURE.REVERSED", Fixture.WebhookId),
        merchant: PaymentMerchant.Platform) && (await f.ViewAsync(platform.PaymentId)).Status == "reversed"
        && await f.TicketsAsync(platform.PaymentId) == 0, "a reversal was not applied");
    Check.Pass("signed notifications: verification, duplicates, ordering, refunds, and reversals");
}

await using (var f = await Fixture.CreateAsync(database))
{
    var routes = new Routes();
    var tenants = new TenantDirectory(new TenantDefinitions(
        [home], [new("a.example.test", home.Id, new TenantSubject("issuer", "owner"))]));
    new PaymentEndpoints(f.Payments, f.Accounts, new Access(), tenants).Map(routes);
    var checkout = await f.StartAsync("seat-1");
    var path = "/api/payments/{paymentId:guid}";

    ApiRequest As(string user, Tenant? tenant = null, string body = "") => new("a.example.test", "/", "", null, body,
        new Dictionary<string, string> { ["paymentId"] = checkout.PaymentId.ToString() })
    { Identity = new(tenant ?? home, new TenantSubject("issuer", user)) };

    Check.That((await routes.CallAsync(HttpMethod.Get, path, As("user-1"))).Status == 200
        && (await routes.CallAsync(HttpMethod.Get, path, As("manager"))).Status == 200
        && (await routes.CallAsync(HttpMethod.Get, path, As("user-2"))).Status == 404
        && (await routes.CallAsync(HttpMethod.Post, path + "/complete", As("user-2"))).Status == 404
        && (await routes.CallAsync(HttpMethod.Get, path, As("user-1", Fixture.Other))).Status == 404, "payment access is wrong");
    Check.That((await routes.CallAsync(HttpMethod.Get, "/api/payments", As("user-1"))).Status == 403
        && (await routes.CallAsync(HttpMethod.Get, "/api/payments/account", As("user-1"))).Status == 403
        && (await routes.CallAsync(HttpMethod.Put, "/api/payments/account", As("user-1"))).Status == 403
        && (await routes.CallAsync(HttpMethod.Delete, "/api/payments/account", As("user-1"))).Status == 403
        && (await routes.CallAsync(HttpMethod.Get, "/api/payments/account", As("manager"))).Status == 200
        && (await routes.CallAsync(HttpMethod.Put, "/api/payments/account", As("manager", body: "{"))).Status == 400,
        "account access is wrong");
    var order = await f.OrderAsync(checkout.PaymentId);
    f.Emulator.Approve(order);
    var notification = f.Emulator.Notify(order, "CHECKOUT.ORDER.APPROVED", Fixture.WebhookId);
    ApiRequest Hook(string host, string body) => new(host, "/", "", null, body,
        new Dictionary<string, string> { ["provider"] = "paypal" })
    { Header = name => notification.Headers.GetValueOrDefault(name) };
    Check.That((await routes.CallAsync(HttpMethod.Post, "/api/payments/webhooks/{provider}", Hook("unknown.test", notification.Body))).Status == 404
        && (await routes.CallAsync(HttpMethod.Post, "/api/payments/webhooks/{provider}", Hook("a.example.test", "{}"))).Status == 400
        && (await routes.CallAsync(HttpMethod.Post, "/api/payments/webhooks/{provider}", Hook("a.example.test", notification.Body))).Status == 204
        && (await f.ViewAsync(checkout.PaymentId)).Status == "completed", "the webhook route is wrong");
    Check.Pass("routes authorize payers and managers and accept only verified notifications");
}

static bool Throws<TException>(Action action) where TException : Exception
{
    try { action(); }
    catch (TException) { return true; }
    return false;
}

internal sealed class Access : IPaymentAccess
{
    public ValueTask<string?> PayerIdAsync(ApiRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromResult<string?>(request.Identity!.Subject.Subject);
    public ValueTask<bool> CanViewAllAsync(ApiRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(request.Identity!.Subject.Subject == "manager");
    public ValueTask<bool> CanManageAccountAsync(ApiRequest request, CancellationToken cancellationToken) =>
        CanViewAllAsync(request, cancellationToken);
}

internal sealed class Routes : IHttpEndpoints
{
    private readonly Dictionary<(HttpMethod, string), ApiHandler> handlers = [];

    public void Map(string pattern, HttpMethod methods, bool requireAuthorization, ApiHandler handler) =>
        handlers[(methods, pattern)] = handler;

    public async Task<ApiResponse> CallAsync(HttpMethod method, string pattern, ApiRequest request) =>
        await handlers[(method, pattern)](request, default);
}
