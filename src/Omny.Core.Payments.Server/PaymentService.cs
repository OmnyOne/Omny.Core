using Omny.Core.Sql;
using Omny.Core.Tenancy;

namespace Omny.Core.Payments.Server;

/// <summary>
/// Starts checkouts and follows each payment until the money arrives or goes back. A result is recorded, and the
/// application's handler runs, in one transaction, however many times the payer or the provider report it.
/// </summary>
public sealed class PaymentService(ITransactionalSql sql, PaymentAccounts accounts, IEnumerable<IPaymentHandler> handlers)
{
    private readonly Dictionary<string, IPaymentHandler> handlers = handlers.ToDictionary(item => item.Purpose, StringComparer.Ordinal);

    public async ValueTask<CheckoutResponse> StartAsync(Tenant tenant, CheckoutRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!handlers.ContainsKey(request.Purpose))
            throw new InvalidOperationException($"No payment handler is registered for '{request.Purpose}'.");
        if (!request.Amount.IsPayable) throw new PaymentRuleException("That amount cannot be paid online.");
        if (!request.ReturnPath.StartsWith('/') || request.ReturnPath.StartsWith("//", StringComparison.Ordinal))
            throw new ArgumentException("The return path must be a path on the same site.", nameof(request));
        var merchant = await accounts.FindAsync(tenant, request.Merchant, cancellationToken)
            ?? throw new PaymentRuleException("Online payment is not available.", 409);
        if (merchant.Currency is { } currency && currency != request.Amount.Currency)
            throw new PaymentRuleException($"Online payment here is in {currency}.", 409);

        var paid = await sql.QueryAsync(tenant, new SqlStatement("""
            SELECT count(*)::bigint FROM omny_payment_claims
            WHERE tenant_id = @tenant_id AND purpose = @purpose AND reference = @reference
            """, new("tenant_id", tenant.Id), new("purpose", request.Purpose), new("reference", request.Reference)),
            row => row.GetInt64(0), cancellationToken);
        if (paid.Single() > 0) throw new PaymentRuleException("This is already paid, or a payment is being processed.", 409);

        var id = Guid.NewGuid();
        var merchantId = request.Merchant == PaymentMerchant.Platform ? "" : tenant.Id;
        await sql.ExecuteAsync(tenant, new SqlStatement("""
            INSERT INTO omny_payments (id, tenant_id, merchant_id, provider, environment, purpose, reference, payer_id,
                description, amount, currency, status, data)
            VALUES (@id, @tenant_id, @merchant_id, @provider, @environment, @purpose, @reference, @payer_id,
                @description, @amount, @currency, 'pending', @data)
            """, new("id", id), new("tenant_id", tenant.Id), new("merchant_id", merchantId),
            new("provider", merchant.Provider.Name), new("environment", merchant.Account.Environment),
            new("purpose", request.Purpose), new("reference", request.Reference), new("payer_id", request.PayerId),
            new("description", request.Description), new("amount", request.Amount.Amount),
            new("currency", request.Amount.Currency), new("data", request.Data)), cancellationToken);

        var back = new Uri(request.Origin, request.ReturnPath).AbsoluteUri;
        back += (back.Contains('?') ? "&" : "?") + "payment=" + id.ToString("D");
        ProviderOrder order;
        try
        {
            order = await merchant.Provider.CreateOrderAsync(merchant.Account, new(id, CustomId(tenant, id),
                request.Description, request.Amount, back, back + "&cancelled=1"), cancellationToken);
        }
        catch (PaymentProviderException exception)
        {
            await SetAsync(tenant, id, PaymentStatuses.Failed, exception.Message, cancellationToken);
            throw;
        }
        await sql.ExecuteAsync(tenant, new SqlStatement("""
            UPDATE omny_payments SET provider_order_id = @order_id, updated_at = now()
            WHERE tenant_id = @tenant_id AND id = @id
            """, new("order_id", order.OrderId), new("tenant_id", tenant.Id), new("id", id)), cancellationToken);
        return new(id, order.ApprovalUrl!);
    }

    public async ValueTask<PaymentView?> FindAsync(Tenant tenant, Guid id, CancellationToken cancellationToken = default) =>
        (await ReadAsync(tenant, id, cancellationToken))?.View;

    /// <summary>The newest payments to one merchant, for one payer or for everyone.</summary>
    public async ValueTask<IReadOnlyList<PaymentView>> ListAsync(Tenant tenant, PaymentMerchant merchant,
        string? payerId = null, CancellationToken cancellationToken = default)
    {
        var rows = await sql.QueryAsync(tenant, new SqlStatement($"""
            SELECT {PaymentRows.Columns} FROM omny_payments
            WHERE tenant_id = @tenant_id AND merchant_id = @merchant_id
              AND (@payer_id::text IS NULL OR payer_id = @payer_id)
            ORDER BY created_at DESC, id LIMIT 200
            """, new("tenant_id", tenant.Id), new("merchant_id", merchant == PaymentMerchant.Platform ? "" : tenant.Id),
            new("payer_id", payerId)), PaymentRows.Read, cancellationToken);
        return rows.Select(item => item.View).ToArray();
    }

    /// <summary>
    /// Asks the provider where the payment stands, takes the money if the payer approved it, and records the result.
    /// It is safe to call at any time and more than once.
    /// </summary>
    public async ValueTask<PaymentView> CompleteAsync(Tenant tenant, Guid id, CancellationToken cancellationToken = default)
    {
        var payment = await ReadAsync(tenant, id, cancellationToken)
            ?? throw new PaymentRuleException("Payment not found.", 404);
        var view = payment.View;
        if (view.Status is PaymentStatuses.Completed or PaymentStatuses.Refunded or PaymentStatuses.Reversed
            || view.ProviderOrderId is not { } orderId) return view;
        var merchant = await accounts.ForPaymentAsync(tenant, payment.Merchant, view.Provider, view.Environment, cancellationToken)
            ?? throw new PaymentRuleException("The account that started this payment is no longer configured.", 409);
        var order = await merchant.Provider.GetOrderAsync(merchant.Account, orderId, cancellationToken);

        if (order.State == ProviderOrderState.Approved)
        {
            if (await handlers[view.Purpose].CheckAsync(tenant, view, cancellationToken) is { } reason)
            {
                await SetAsync(tenant, id, PaymentStatuses.Failed, reason + " No money was taken.", cancellationToken);
                return (await ReadAsync(tenant, id, cancellationToken))!.View;
            }
            if (!await ClaimAsync(sql, tenant, view, cancellationToken))
            {
                await SetAsync(tenant, id, PaymentStatuses.Failed, "Another payment already covers this. No money was taken.",
                    cancellationToken);
                return (await ReadAsync(tenant, id, cancellationToken))!.View;
            }
            await SetAsync(tenant, id, PaymentStatuses.Capturing, null, cancellationToken);
            try
            {
                order = await merchant.Provider.CaptureOrderAsync(merchant.Account, orderId, id.ToString("D"), cancellationToken);
            }
            catch (PaymentProviderException exception) when (exception.Declined)
            {
                await ReleaseAsync(sql, tenant, id, cancellationToken);
                await SetAsync(tenant, id, PaymentStatuses.Failed, exception.Message, cancellationToken);
                return (await ReadAsync(tenant, id, cancellationToken))!.View;
            }
            // Any other failure leaves the payment capturing: the money may have moved, and the next call finds out.
        }

        await ApplyAsync(tenant, payment, order, cancellationToken);
        return (await ReadAsync(tenant, id, cancellationToken))!.View;
    }

    /// <summary>Records that the payer left the provider without paying.</summary>
    public async ValueTask<PaymentView> CancelAsync(Tenant tenant, Guid id, CancellationToken cancellationToken = default)
    {
        await sql.ExecuteAsync(tenant, new SqlStatement("""
            UPDATE omny_payments SET status = 'cancelled', updated_at = now()
            WHERE tenant_id = @tenant_id AND id = @id AND status = 'pending'
            """, new("tenant_id", tenant.Id), new("id", id)), cancellationToken);
        return (await ReadAsync(tenant, id, cancellationToken))?.View
            ?? throw new PaymentRuleException("Payment not found.", 404);
    }

    /// <summary>
    /// Applies a provider notification sent to a tenant's host. Returns false when it cannot be verified.
    /// </summary>
    public async ValueTask<bool> HandleEventAsync(Tenant host, PaymentMerchant merchant, string providerName,
        Func<string, string?> header, string body, CancellationToken cancellationToken = default)
    {
        ActiveMerchant? account = merchant == PaymentMerchant.Platform
            ? await accounts.FindAsync(host, merchant, cancellationToken)
            : await TenantAccountAsync(host, providerName, cancellationToken);
        if (account is null || account.Provider.Name != providerName) return false;
        if (await account.Provider.ReadEventAsync(account.Account, header, body, cancellationToken) is not { } notice) return false;
        if (notice.Kind == ProviderEventKind.Other) return true;

        // The custom ID was signed by the provider. A platform notification can arrive on any tenant's host.
        var tenant = host;
        Guid? id = null;
        if (notice.CustomId?.Split('|') is [var tenantId, var paymentId] && Guid.TryParse(paymentId, out var parsed))
        {
            if (tenantId != host.Id)
            {
                if (merchant == PaymentMerchant.Tenant) return true;
                tenant = new Tenant(tenantId);
            }
            id = parsed;
        }
        var merchantId = merchant == PaymentMerchant.Platform ? "" : tenant.Id;
        id ??= await FindByProviderAsync(tenant, merchantId, providerName, notice, cancellationToken);
        if (id is not { } found || await ReadAsync(tenant, found, cancellationToken) is not { } payment
            || payment.MerchantId != merchantId || payment.View.Provider != providerName
            || notice.OrderId is { } order && payment.View.ProviderOrderId != order) return true;

        var seen = await sql.QueryAsync(tenant, new SqlStatement("""
            SELECT count(*)::bigint FROM omny_payment_events
            WHERE tenant_id = @tenant_id AND merchant_id = @merchant_id AND provider = @provider AND event_id = @event_id
            """, new("tenant_id", tenant.Id), new("merchant_id", merchantId), new("provider", providerName),
            new("event_id", notice.EventId)), row => row.GetInt64(0), cancellationToken);
        if (seen.Single() > 0) return true;

        switch (notice.Kind)
        {
            case ProviderEventKind.OrderApproved or ProviderEventKind.CaptureCompleted or ProviderEventKind.CaptureFailed:
                // The provider's current state decides, so notifications out of order cannot undo a result.
                await CompleteAsync(tenant, found, cancellationToken);
                await RecordAsync(sql, tenant, merchantId, providerName, found, notice, cancellationToken);
                break;
            case ProviderEventKind.CaptureRefunded or ProviderEventKind.CaptureReversed:
                await ReturnMoneyAsync(tenant, payment, notice, cancellationToken);
                break;
        }
        return true;
    }

    private async ValueTask<ActiveMerchant?> TenantAccountAsync(Tenant tenant, string providerName,
        CancellationToken cancellationToken) =>
        // Notifications for earlier payments must still arrive after the tenant stops taking new ones.
        await accounts.ForPaymentAsync(tenant, PaymentMerchant.Tenant, providerName, PaymentEnvironments.Sandbox, cancellationToken)
        ?? await accounts.ForPaymentAsync(tenant, PaymentMerchant.Tenant, providerName, PaymentEnvironments.Live, cancellationToken);

    private async ValueTask ApplyAsync(Tenant tenant, StoredPayment payment, ProviderOrder order,
        CancellationToken cancellationToken)
    {
        var view = payment.View;
        switch (order.State)
        {
            case ProviderOrderState.Pending:
                await ClaimAsync(sql, tenant, view, cancellationToken);
                await SetAsync(tenant, view.Id, PaymentStatuses.Capturing, "The provider is still processing this payment.",
                    cancellationToken);
                return;
            case ProviderOrderState.Failed:
                await ReleaseAsync(sql, tenant, view.Id, cancellationToken);
                await SetAsync(tenant, view.Id, PaymentStatuses.Failed, "The payment did not go through.", cancellationToken);
                return;
            case not ProviderOrderState.Completed:
                return;
        }

        await sql.InTransactionAsync(tenant, async (session, token) =>
        {
            var updated = await session.ExecuteAsync(tenant, new SqlStatement("""
                UPDATE omny_payments SET status = 'completed', provider_capture_id = @capture_id, issue = NULL,
                    completed_at = now(), updated_at = now()
                WHERE tenant_id = @tenant_id AND id = @id AND status IN ('pending', 'capturing', 'failed', 'cancelled')
                """, new("capture_id", order.CaptureId), new("tenant_id", tenant.Id), new("id", view.Id)), token);
            if (updated != 1) return;
            var completed = view with { Status = PaymentStatuses.Completed, ProviderCaptureId = order.CaptureId };
            string? issue;
            if (order.Captured is { } captured && (captured.Amount != view.Amount || captured.Currency != view.Currency))
                issue = $"The provider took {captured} instead of {new Money(view.Amount, view.Currency)}.";
            else if (!await ClaimAsync(session, tenant, view, token))
                issue = "This was paid twice. Refund this payment at the provider.";
            else
                issue = await handlers[view.Purpose].CompletedAsync(session, tenant, completed, token);
            if (issue is not null)
                await session.ExecuteAsync(tenant, new SqlStatement("""
                    UPDATE omny_payments SET issue = @issue WHERE tenant_id = @tenant_id AND id = @id
                    """, new("issue", issue), new("tenant_id", tenant.Id), new("id", view.Id)), token);
        }, cancellationToken);
    }

    private async ValueTask ReturnMoneyAsync(Tenant tenant, StoredPayment payment, ProviderEvent notice,
        CancellationToken cancellationToken)
    {
        var id = payment.View.Id;
        await sql.InTransactionAsync(tenant, async (session, token) =>
        {
            var current = (await session.QueryAsync(tenant, new SqlStatement($"""
                SELECT {PaymentRows.Columns} FROM omny_payments WHERE tenant_id = @tenant_id AND id = @id FOR UPDATE
                """, new("tenant_id", tenant.Id), new("id", id)), PaymentRows.Read, token)).Single().View;
            if (!await RecordAsync(session, tenant, payment.MerchantId, current.Provider, id, notice, token)) return;
            if (current.Status is PaymentStatuses.Refunded or PaymentStatuses.Reversed) return;

            // Several partial refunds can return the whole payment.
            var returned = (await session.QueryAsync(tenant, new SqlStatement("""
                SELECT COALESCE(sum(amount), 0)::text FROM omny_payment_events
                WHERE tenant_id = @tenant_id AND payment_id = @id AND amount IS NOT NULL
                """, new("tenant_id", tenant.Id), new("id", id)),
                row => decimal.Parse(row.GetString(0), System.Globalization.CultureInfo.InvariantCulture), token)).Single();
            if (notice.Kind == ProviderEventKind.CaptureRefunded && notice.Amount is { } && returned < current.Amount)
            {
                await session.ExecuteAsync(tenant, new SqlStatement("""
                    UPDATE omny_payments SET issue = @issue, updated_at = now() WHERE tenant_id = @tenant_id AND id = @id
                    """, new("issue", $"Partly refunded at the provider: {new Money(returned, current.Currency)}."),
                    new("tenant_id", tenant.Id), new("id", id)), token);
                return;
            }
            var status = notice.Kind == ProviderEventKind.CaptureRefunded ? PaymentStatuses.Refunded : PaymentStatuses.Reversed;
            await session.ExecuteAsync(tenant, new SqlStatement("""
                UPDATE omny_payments SET status = @status, issue = NULL, updated_at = now()
                WHERE tenant_id = @tenant_id AND id = @id
                """, new("status", status), new("tenant_id", tenant.Id), new("id", id)), token);
            await ReleaseAsync(session, tenant, id, token);
            if (current.Status == PaymentStatuses.Completed)
                await handlers[current.Purpose].RefundedAsync(session, tenant, current with { Status = status }, token);
        }, cancellationToken);
    }

    private static async ValueTask<bool> RecordAsync(ISql session, Tenant tenant, string merchantId, string provider,
        Guid paymentId, ProviderEvent notice, CancellationToken cancellationToken) =>
        await session.ExecuteAsync(tenant, new SqlStatement("""
            INSERT INTO omny_payment_events (merchant_id, provider, event_id, tenant_id, payment_id, event_type, amount)
            VALUES (@merchant_id, @provider, @event_id, @tenant_id, @payment_id, @event_type, @amount::numeric)
            ON CONFLICT DO NOTHING
            """, new("merchant_id", merchantId), new("provider", provider), new("event_id", notice.EventId),
            new("tenant_id", tenant.Id), new("payment_id", paymentId), new("event_type", notice.Type),
            new("amount", notice.Kind == ProviderEventKind.CaptureRefunded
                ? notice.Amount?.Amount.ToString(System.Globalization.CultureInfo.InvariantCulture) : null)),
            cancellationToken) == 1;

    private async ValueTask<Guid?> FindByProviderAsync(Tenant tenant, string merchantId, string provider,
        ProviderEvent notice, CancellationToken cancellationToken)
    {
        var rows = await sql.QueryAsync(tenant, new SqlStatement("""
            SELECT id FROM omny_payments
            WHERE tenant_id = @tenant_id AND merchant_id = @merchant_id AND provider = @provider
              AND (provider_order_id = @order_id OR provider_capture_id = @capture_id)
            """, new("tenant_id", tenant.Id), new("merchant_id", merchantId), new("provider", provider),
            new("order_id", notice.OrderId ?? ""), new("capture_id", notice.CaptureId ?? "")),
            row => row.GetGuid(0), cancellationToken);
        return rows.Count == 1 ? rows[0] : null;
    }

    private static async ValueTask<bool> ClaimAsync(ISql session, Tenant tenant, PaymentView payment,
        CancellationToken cancellationToken)
    {
        SqlParameter[] parameters =
        [
            new("tenant_id", tenant.Id), new("purpose", payment.Purpose), new("reference", payment.Reference),
            new("payment_id", payment.Id)
        ];
        if (await session.ExecuteAsync(tenant, new SqlStatement("""
            INSERT INTO omny_payment_claims (tenant_id, purpose, reference, payment_id)
            VALUES (@tenant_id, @purpose, @reference, @payment_id)
            ON CONFLICT DO NOTHING
            """, parameters), cancellationToken) == 1) return true;
        var owner = await session.QueryAsync(tenant, new SqlStatement("""
            SELECT payment_id FROM omny_payment_claims
            WHERE tenant_id = @tenant_id AND purpose = @purpose AND reference = @reference
            """, parameters[..3]), row => row.GetGuid(0), cancellationToken);
        return owner.Count == 1 && owner[0] == payment.Id;
    }

    private static async ValueTask ReleaseAsync(ISql session, Tenant tenant, Guid paymentId,
        CancellationToken cancellationToken) =>
        await session.ExecuteAsync(tenant, new SqlStatement("""
            DELETE FROM omny_payment_claims WHERE tenant_id = @tenant_id AND payment_id = @payment_id
            """, new("tenant_id", tenant.Id), new("payment_id", paymentId)), cancellationToken);

    // Never overwrites a result that moved money.
    private async ValueTask SetAsync(Tenant tenant, Guid id, string status, string? issue, CancellationToken cancellationToken) =>
        await sql.ExecuteAsync(tenant, new SqlStatement("""
            UPDATE omny_payments SET status = @status, issue = @issue, updated_at = now()
            WHERE tenant_id = @tenant_id AND id = @id AND status NOT IN ('completed', 'refunded', 'reversed')
            """, new("status", status), new("issue", issue), new("tenant_id", tenant.Id), new("id", id)), cancellationToken);

    private async ValueTask<StoredPayment?> ReadAsync(Tenant tenant, Guid id, CancellationToken cancellationToken)
    {
        var rows = await sql.QueryAsync(tenant, new SqlStatement($"""
            SELECT {PaymentRows.Columns} FROM omny_payments WHERE tenant_id = @tenant_id AND id = @id
            """, new("tenant_id", tenant.Id), new("id", id)), PaymentRows.Read, cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    private static string CustomId(Tenant tenant, Guid paymentId) => $"{tenant.Id}|{paymentId:D}";
}
