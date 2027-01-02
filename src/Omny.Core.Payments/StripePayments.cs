using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Omny.Core.Payments;

public sealed record StripeSettings(string? SecretKey, string? WebhookSecret, string? PriceId, string ApiUrl = "https://api.stripe.com")
{
    public static StripeSettings From(Func<string, string?> setting)
    {
        string? Read(string name) => setting(name) is { Length: > 0 } value ? value : null;
        return new(Read("OMNY_STRIPE_SECRET_KEY"), Read("OMNY_STRIPE_WEBHOOK_SECRET"), Read("OMNY_STRIPE_PRICE_ID"),
            Read("OMNY_STRIPE_API_URL")?.TrimEnd('/') ?? "https://api.stripe.com");
    }
}

/// <summary>
/// Stripe Checkout subscriptions. Send <c>checkout.session.completed</c>,
/// <c>checkout.session.async_payment_succeeded</c>, <c>customer.subscription.updated</c>, and
/// <c>customer.subscription.deleted</c> to the application's webhook.
/// </summary>
public sealed class StripePayments(StripeSettings settings, TaxRate? tax, HttpClient http, TimeProvider clock) : IPaymentProvider
{
    private const string ReferenceKey = "reference";
    private static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);
    private string? taxRateId;

    public string Name => "stripe";
    public bool CanCharge => settings.SecretKey is not null && settings.PriceId is not null;
    public TaxRate? Tax => tax;

    public async Task<string?> CreateCheckoutAsync(SubscriptionCheckout checkout, CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>
        {
            ["mode"] = "subscription",
            ["line_items[0][price]"] = settings.PriceId!,
            ["line_items[0][quantity]"] = "1",
            ["client_reference_id"] = checkout.Reference,
            [$"metadata[{ReferenceKey}]"] = checkout.Reference,
            [$"subscription_data[metadata][{ReferenceKey}]"] = checkout.Reference,
            // A code that brings the total to zero needs no card, which checks live settings without a payment.
            ["allow_promotion_codes"] = "true",
            ["payment_method_collection"] = "if_required",
            ["success_url"] = checkout.SuccessUrl,
            ["cancel_url"] = checkout.CancelUrl
        };
        if (checkout.CustomerId is { } customer) form["customer"] = customer;
        if (tax is not null)
        {
            // Never sell untaxed because the rate could not be set up.
            if (await TaxRateIdAsync(cancellationToken) is not { } id) return null;
            form["subscription_data[default_tax_rates][0]"] = id;
        }
        return Text(await SendAsync(HttpMethod.Post, "/v1/checkout/sessions", form, cancellationToken), "url");
    }

    public async Task<string?> CreatePortalAsync(string customerId, string returnUrl, CancellationToken cancellationToken) =>
        Text(await SendAsync(HttpMethod.Post, "/v1/billing_portal/sessions",
            new() { ["customer"] = customerId, ["return_url"] = returnUrl }, cancellationToken), "url");

    /// <summary>Stripe applies a rate by ID, so this finds the matching active rate, or creates it once.</summary>
    private async Task<string?> TaxRateIdAsync(CancellationToken cancellationToken)
    {
        if (taxRateId is not null) return taxRateId;
        if (await SendAsync(HttpMethod.Get, "/v1/tax_rates?active=true&limit=100", null, cancellationToken) is not { } list
            || !list.TryGetProperty("data", out var rates)) return null;
        foreach (var rate in rates.EnumerateArray())
            if (rate.GetProperty("percentage").GetDecimal() == tax!.Percentage
                && rate.GetProperty("inclusive").GetBoolean() == tax.Inclusive && Text(rate, "display_name") == tax.Name)
                return taxRateId = Text(rate, "id");
        var created = await SendAsync(HttpMethod.Post, "/v1/tax_rates", new()
        {
            ["display_name"] = tax!.Name,
            ["percentage"] = tax.Percentage.ToString(CultureInfo.InvariantCulture),
            ["inclusive"] = tax.Inclusive ? "true" : "false"
        }, cancellationToken);
        return taxRateId = Text(created, "id");
    }

    public PaymentNotification ReadNotification(string body, Func<string, string?> header)
    {
        if (!IsSigned(body, header("Stripe-Signature"))) return PaymentNotification.Refused;
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        var type = Text(root, "type");
        var item = root.GetProperty("data").GetProperty("object");
        if (!item.TryGetProperty("metadata", out var metadata) || Text(metadata, ReferenceKey) is not { } reference)
            return PaymentNotification.Ignored;

        SubscriptionState? state = null;
        string? subscription = null;
        switch (type)
        {
            case "checkout.session.completed" or "checkout.session.async_payment_succeeded":
                // A total of zero is settled without a payment.
                if (Text(item, "payment_status") is not ("paid" or "no_payment_required")) break;
                state = SubscriptionState.Active;
                subscription = Text(item, "subscription");
                break;
            case "customer.subscription.updated" or "customer.subscription.deleted":
                state = Text(item, "status") switch
                {
                    // Stripe retries a late renewal for a while before it gives up.
                    "active" or "trialing" or "past_due" => SubscriptionState.Active,
                    "canceled" or "unpaid" or "paused" or "incomplete_expired" => SubscriptionState.Suspended,
                    _ => null
                };
                subscription = Text(item, "id");
                break;
        }
        return state is not { } known || subscription is null
            ? PaymentNotification.Ignored
            : new(true, new(reference, known, subscription, Text(item, "customer"), root.GetProperty("created").GetInt64()));
    }

    private bool IsSigned(string body, string? signatureHeader)
    {
        if (settings.WebhookSecret is not { } secret || signatureHeader is null) return false;
        long? timestamp = null;
        var signatures = new List<string>();
        foreach (var part in signatureHeader.Split(','))
        {
            var pair = part.Split('=', 2);
            if (pair.Length != 2) continue;
            if (pair[0] == "t" && long.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out var value)) timestamp = value;
            else if (pair[0] == "v1") signatures.Add(pair[1]);
        }
        if (timestamp is not { } sent || Math.Abs(clock.GetUtcNow().ToUnixTimeSeconds() - sent) > Tolerance.TotalSeconds) return false;
        var expected = Encoding.ASCII.GetBytes(Convert.ToHexStringLower(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(sent.ToString(CultureInfo.InvariantCulture) + "." + body))));
        return signatures.Any(signature => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(signature), expected));
    }

    private async Task<JsonElement?> SendAsync(HttpMethod method, string path, Dictionary<string, string>? form,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, settings.ApiUrl + path)
        {
            Content = form is null ? null : new FormUrlEncodedContent(form)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.SecretKey);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                Console.Error.WriteLine($"Stripe refused {path} with {(int)response.StatusCode}: {body}");
                return null;
            }
            using var json = JsonDocument.Parse(body);
            return json.RootElement.Clone();
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Stripe could not be reached for {path}: {error.Message}");
            return null;
        }
    }

    private static string? Text(JsonElement? element, string name) =>
        element is { ValueKind: JsonValueKind.Object } item && item.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
