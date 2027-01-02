using System.Globalization;

namespace Omny.Core.Payments;

/// <summary>Builds the configured provider. Another provider is another <see cref="IPaymentProvider"/> and a case here.</summary>
public static class PaymentProviders
{
    public const string ProviderVariable = "OMNY_PAYMENTS_PROVIDER";
    public const string TaxPercentVariable = "OMNY_PAYMENTS_TAX_PERCENT";
    public const string TaxInclusiveVariable = "OMNY_PAYMENTS_TAX_INCLUSIVE";
    public const string TaxNameVariable = "OMNY_PAYMENTS_TAX_NAME";

    public static IPaymentProvider Create(Func<string, string?> setting, HttpClient http, TimeProvider? clock = null)
    {
        var name = setting(ProviderVariable) is { Length: > 0 } configured ? configured.ToLowerInvariant() : "stripe";
        var tax = ReadTax(setting);
        return name switch
        {
            "stripe" => new StripePayments(StripeSettings.From(setting), tax, http, clock ?? TimeProvider.System),
            _ => throw new InvalidOperationException($"Unsupported {ProviderVariable} '{name}'. Use 'stripe'.")
        };
    }

    /// <summary>Returns null when no percentage is set, or it is zero.</summary>
    public static TaxRate? ReadTax(Func<string, string?> setting)
    {
        if (setting(TaxPercentVariable) is not { Length: > 0 } text) return null;
        if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var percentage)
            || percentage > 100 || decimal.Round(percentage, 4) != percentage)
            throw new InvalidOperationException($"{TaxPercentVariable} must be from 0 to 100, with at most four decimals.");
        var inclusive = setting(TaxInclusiveVariable)?.ToLowerInvariant() switch
        {
            null or "" or "true" => true,
            "false" => false,
            _ => throw new InvalidOperationException($"{TaxInclusiveVariable} must be 'true' or 'false'.")
        };
        return percentage == 0 ? null : new(percentage, inclusive, setting(TaxNameVariable) is { Length: > 0 } label ? label : "tax");
    }
}
