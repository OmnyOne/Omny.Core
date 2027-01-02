using System.Globalization;
using Omny.Core.Sql;

namespace Omny.Core.Payments.Server;

internal sealed record StoredPayment(PaymentView View, string MerchantId)
{
    public PaymentMerchant Merchant => MerchantId.Length == 0 ? PaymentMerchant.Platform : PaymentMerchant.Tenant;
}

internal static class PaymentRows
{
    public const string Columns = """
        id, purpose, reference, payer_id, description, amount::text, currency, status, provider, environment,
        COALESCE(provider_order_id, ''), COALESCE(provider_capture_id, ''), COALESCE(issue, ''), created_at::text,
        COALESCE(completed_at::text, ''), merchant_id, COALESCE(data, '')
        """;

    public static StoredPayment Read(ISqlRow row) => new(new PaymentView(row.GetGuid(0), row.GetString(1), row.GetString(2),
        row.GetString(3), row.GetString(4), decimal.Parse(row.GetString(5), CultureInfo.InvariantCulture), row.GetString(6),
        row.GetString(7), row.GetString(8), row.GetString(9), Optional(row.GetString(10)), Optional(row.GetString(11)),
        Optional(row.GetString(12)), Time(row.GetString(13)),
        row.GetString(14) is { Length: > 0 } completed ? Time(completed) : null, Optional(row.GetString(16))), row.GetString(15));

    public static DateTimeOffset Time(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static string? Optional(string value) => value.Length == 0 ? null : value;
}
