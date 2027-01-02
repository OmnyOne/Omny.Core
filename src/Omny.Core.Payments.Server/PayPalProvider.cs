using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Omny.Core.Payments.Server;

/// <summary>Where PayPal is reached.</summary>
/// <param name="ApiOverride">
/// A loopback address that stands in for PayPal in development and tests. Other addresses are refused, so that
/// configuration cannot send account credentials elsewhere.
/// </param>
public sealed record PayPalOptions(Uri? ApiOverride = null);

/// <summary>PayPal Checkout through the Orders v2 REST API.</summary>
public sealed class PayPalProvider : IPaymentProvider
{
    public const string ProviderName = "paypal";

    private readonly HttpClient http;
    private readonly Uri? apiOverride;
    private readonly TimeProvider time;
    private readonly ConcurrentDictionary<string, (string Token, DateTimeOffset Expires)> tokens = new(StringComparer.Ordinal);

    public PayPalProvider(HttpClient http, PayPalOptions? options = null, TimeProvider? time = null)
    {
        this.http = http;
        this.time = time ?? TimeProvider.System;
        apiOverride = options?.ApiOverride;
        if (apiOverride is { IsLoopback: false })
            throw new ArgumentException("The PayPal API override must be a loopback address.", nameof(options));
    }

    public string Name => ProviderName;

    private Uri Api(ProviderAccount account, string path) => new(apiOverride ?? new Uri(account.Environment switch
    {
        PaymentEnvironments.Sandbox => "https://api-m.sandbox.paypal.com",
        PaymentEnvironments.Live => "https://api-m.paypal.com",
        _ => throw new PaymentProviderException("Unknown PayPal environment.")
    }), path);

    public async Task VerifyAccountAsync(ProviderAccount account, CancellationToken cancellationToken) =>
        await TokenAsync(account, fresh: true, cancellationToken);

    public async Task<ProviderOrder> CreateOrderAsync(ProviderAccount account, ProviderOrderRequest request,
        CancellationToken cancellationToken)
    {
        var body = Write(json =>
        {
            json.WriteString("intent", "CAPTURE");
            json.WriteStartArray("purchase_units");
            json.WriteStartObject();
            json.WriteString("reference_id", request.PaymentId.ToString("D"));
            json.WriteString("custom_id", request.CustomId);
            json.WriteString("description", request.Description.Length <= 127 ? request.Description : request.Description[..127]);
            json.WriteStartObject("amount");
            json.WriteString("currency_code", request.Amount.Currency);
            json.WriteString("value", request.Amount.Format());
            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteStartObject("payment_source");
            json.WriteStartObject("paypal");
            json.WriteStartObject("experience_context");
            json.WriteString("return_url", request.ReturnUrl);
            json.WriteString("cancel_url", request.CancelUrl);
            json.WriteString("user_action", "PAY_NOW");
            json.WriteString("shipping_preference", "NO_SHIPPING");
            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndObject();
        });
        using var response = await SendAsync(account, HttpMethod.Post, "/v2/checkout/orders", body,
            request.PaymentId.ToString("D"), cancellationToken);
        var order = ReadOrder(response.RootElement);
        return order.ApprovalUrl is null
            ? throw new PaymentProviderException("PayPal returned no approval link.")
            : order;
    }

    public async Task<ProviderOrder> GetOrderAsync(ProviderAccount account, string orderId, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(account, HttpMethod.Get, "/v2/checkout/orders/" + Uri.EscapeDataString(orderId),
            null, null, cancellationToken);
        return ReadOrder(response.RootElement);
    }

    public async Task<ProviderOrder> CaptureOrderAsync(ProviderAccount account, string orderId, string idempotencyKey,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendAsync(account, HttpMethod.Post,
                $"/v2/checkout/orders/{Uri.EscapeDataString(orderId)}/capture", "{}", "capture-" + idempotencyKey,
                cancellationToken);
            return ReadOrder(response.RootElement);
        }
        catch (PaymentProviderException exception) when (exception.Code == "ORDER_ALREADY_CAPTURED")
        {
            return await GetOrderAsync(account, orderId, cancellationToken);
        }
    }

    public async Task<ProviderEvent?> ReadEventAsync(ProviderAccount account, Func<string, string?> header, string body,
        CancellationToken cancellationToken)
    {
        if (account.WebhookId.Length == 0) return null;
        string?[] values =
        [
            header("PayPal-Auth-Algo"), header("PayPal-Cert-Url"), header("PayPal-Transmission-Id"),
            header("PayPal-Transmission-Sig"), header("PayPal-Transmission-Time")
        ];
        if (values.Any(string.IsNullOrEmpty)) return null;

        JsonDocument parsed;
        try { parsed = JsonDocument.Parse(body); }
        catch (JsonException) { return null; }
        using (parsed)
        {
            var root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "id") is not { } eventId
                || Text(root, "event_type") is not { } type) return null;

            var request = Write(json =>
            {
                json.WriteString("auth_algo", values[0]);
                json.WriteString("cert_url", values[1]);
                json.WriteString("transmission_id", values[2]);
                json.WriteString("transmission_sig", values[3]);
                json.WriteString("transmission_time", values[4]);
                json.WriteString("webhook_id", account.WebhookId);
                json.WritePropertyName("webhook_event");
                // PayPal signs the notification as sent, so it must not be rewritten.
                json.WriteRawValue(body);
            });
            using var verified = await SendAsync(account, HttpMethod.Post, "/v1/notifications/verify-webhook-signature",
                request, null, cancellationToken);
            if (Text(verified.RootElement, "verification_status") != "SUCCESS") return null;
            return ReadEvent(eventId, type, root);
        }
    }

    private static ProviderEvent ReadEvent(string eventId, string type, JsonElement root)
    {
        var kind = type switch
        {
            "CHECKOUT.ORDER.APPROVED" => ProviderEventKind.OrderApproved,
            "PAYMENT.CAPTURE.COMPLETED" => ProviderEventKind.CaptureCompleted,
            "PAYMENT.CAPTURE.DENIED" or "PAYMENT.CAPTURE.DECLINED" => ProviderEventKind.CaptureFailed,
            "PAYMENT.CAPTURE.REFUNDED" => ProviderEventKind.CaptureRefunded,
            "PAYMENT.CAPTURE.REVERSED" => ProviderEventKind.CaptureReversed,
            _ => ProviderEventKind.Other
        };
        if (kind == ProviderEventKind.Other || !root.TryGetProperty("resource", out var resource)
            || resource.ValueKind != JsonValueKind.Object)
            return new(eventId, type, ProviderEventKind.Other, null, null, null, null);

        if (kind == ProviderEventKind.OrderApproved)
        {
            var unit = First(resource, "purchase_units");
            return new(eventId, type, kind, unit is { } value ? Text(value, "custom_id") : null, Text(resource, "id"), null, null);
        }

        string? orderId = null;
        if (resource.TryGetProperty("supplementary_data", out var data) && data.TryGetProperty("related_ids", out var related))
            orderId = Text(related, "order_id");
        var captureId = Text(resource, "id");
        // A refund's resource is the refund, which links up to the capture it returns.
        if (kind == ProviderEventKind.CaptureRefunded || resource.TryGetProperty("amount", out _) == false)
            captureId = Link(resource, "up") is { } up ? up.TrimEnd('/').Split('/')[^1] : captureId;
        return new(eventId, type, kind, Text(resource, "custom_id"), orderId, captureId, Amount(resource));
    }

    private static ProviderOrder ReadOrder(JsonElement order)
    {
        var id = Text(order, "id") ?? throw new PaymentProviderException("PayPal returned no order.");
        var status = Text(order, "status");
        var capture = First(order, "purchase_units") is { } unit && unit.TryGetProperty("payments", out var payments)
            ? First(payments, "captures")
            : null;
        var state = status switch
        {
            "CREATED" or "SAVED" or "PAYER_ACTION_REQUIRED" => ProviderOrderState.AwaitingPayer,
            "APPROVED" => ProviderOrderState.Approved,
            "COMPLETED" => capture is not { } taken ? ProviderOrderState.Pending : Text(taken, "status") switch
            {
                // A later refund is reported separately. The money did arrive.
                "COMPLETED" or "REFUNDED" or "PARTIALLY_REFUNDED" => ProviderOrderState.Completed,
                "DECLINED" or "FAILED" => ProviderOrderState.Failed,
                _ => ProviderOrderState.Pending
            },
            _ => ProviderOrderState.Failed
        };
        return new(id, state, Link(order, "payer-action") ?? Link(order, "approve"),
            capture is { } found ? Text(found, "id") : null, capture is { } amount ? Amount(amount) : null);
    }

    private async Task<JsonDocument> SendAsync(ProviderAccount account, HttpMethod method, string path, string? body,
        string? requestId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await TokenAsync(account, fresh: attempt > 0, cancellationToken);
            using var request = new HttpRequestMessage(method, Api(account, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.TryAddWithoutValidation("Prefer", "return=representation");
            if (requestId is not null) request.Headers.TryAddWithoutValidation("PayPal-Request-Id", requestId);
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await TransmitAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0) continue;
            return await ReadAsync(response, cancellationToken);
        }
    }

    private async Task<string> TokenAsync(ProviderAccount account, bool fresh, CancellationToken cancellationToken)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{account.Environment}\n{account.ClientId}\n{account.ClientSecret}")));
        if (!fresh && tokens.TryGetValue(key, out var cached) && cached.Expires > time.GetUtcNow())
            return cached.Token;

        using var request = new HttpRequestMessage(HttpMethod.Post, Api(account, "/v1/oauth2/token"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{account.ClientId}:{account.ClientSecret}")));
        request.Content = new FormUrlEncodedContent([new("grant_type", "client_credentials")]);
        using var response = await TransmitAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new PaymentProviderException("PayPal did not accept the client ID and secret for this environment.",
                "INVALID_CLIENT");
        using var json = await ReadAsync(response, cancellationToken);
        var token = Text(json.RootElement, "access_token")
            ?? throw new PaymentProviderException("PayPal returned no access token.");
        var lifetime = json.RootElement.TryGetProperty("expires_in", out var seconds) && seconds.TryGetInt64(out var value)
            ? value : 0;
        tokens[key] = (token, time.GetUtcNow().AddSeconds(Math.Max(0, lifetime - 60)));
        return token;
    }

    private async Task<HttpResponseMessage> TransmitAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try { return await http.SendAsync(request, cancellationToken); }
        catch (HttpRequestException exception)
        {
            throw new PaymentProviderException("PayPal could not be reached. Try again.", inner: exception);
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PaymentProviderException("PayPal did not answer in time. Try again.", inner: exception);
        }
    }

    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        JsonDocument? document = null;
        try { document = JsonDocument.Parse(text); }
        catch (JsonException) { }
        if (response.IsSuccessStatusCode && document is not null) return document;
        using (document)
        {
            var root = document?.RootElement ?? default;
            var code = document is not null && First(root, "details") is { } detail ? Text(detail, "issue") : null;
            code ??= document is not null ? Text(root, "name") : null;
            var declined = code is "INSTRUMENT_DECLINED" or "PAYER_ACTION_REQUIRED" or "TRANSACTION_REFUSED";
            throw new PaymentProviderException(declined
                ? "PayPal declined the payment. Choose another way to pay."
                : string.Create(CultureInfo.InvariantCulture, $"PayPal refused the request ({code ?? ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)})."),
                code, declined);
        }
    }

    private static string Write(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            write(json);
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static JsonElement? First(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var array)
        && array.ValueKind == JsonValueKind.Array && array.GetArrayLength() > 0 ? array[0] : null;

    private static string? Link(JsonElement element, string relation)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("links", out var links)
            || links.ValueKind != JsonValueKind.Array) return null;
        foreach (var link in links.EnumerateArray())
            if (Text(link, "rel") == relation) return Text(link, "href");
        return null;
    }

    private static Money? Amount(JsonElement element) =>
        element.TryGetProperty("amount", out var amount) && Text(amount, "currency_code") is { } currency
        && decimal.TryParse(Text(amount, "value"), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            ? new Money(value, currency) : null;
}
