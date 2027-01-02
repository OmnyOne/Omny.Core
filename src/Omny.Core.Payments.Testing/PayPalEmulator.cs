using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Omny.Core.Payments.Testing;

public sealed record EmulatorRequest(string Method, string Path, string Query, Func<string, string?> Header, string Body);

public sealed record EmulatorResponse(int Status, string Body, string ContentType = "application/json",
    string? Location = null);

/// <summary>A signed webhook notification, ready to post to the application.</summary>
public sealed record EmulatorNotification(string Body, IReadOnlyDictionary<string, string> Headers);

/// <summary>
/// A local stand-in for the parts of PayPal's REST API that <c>PayPalProvider</c> uses, for development and automated
/// tests. It keeps orders in memory and moves no money. It follows PayPal's documented shapes and error codes, but it
/// is not PayPal: check changes against the sandbox too.
/// </summary>
/// <remarks>
/// Any client ID starting with "emulator-" is accepted with the secret <see cref="ClientSecret"/>.
/// </remarks>
public sealed class PayPalEmulator : HttpMessageHandler
{
    public const string ClientSecret = "emulator-secret";

    private readonly ConcurrentDictionary<string, Order> orders = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> tokens = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> created = new(StringComparer.Ordinal);
    private readonly byte[] signingKey = RandomNumberGenerator.GetBytes(32);
    private readonly Lock gate = new();

    /// <summary>The address buyers are sent to for approval.</summary>
    public Uri BaseAddress { get; set; } = new("http://127.0.0.1:5091");

    /// <summary>The number of times money was actually taken.</summary>
    public int Captures { get; private set; }

    /// <summary>Makes the next captures fail as a lost response would: the money moves but the caller sees an error.</summary>
    public int LoseCaptureResponses { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var result = Handle(new(request.Method.Method, request.RequestUri!.AbsolutePath, request.RequestUri.Query,
            name => request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null, body));
        return new HttpResponseMessage((HttpStatusCode)result.Status)
        {
            Content = new StringContent(result.Body, Encoding.UTF8, result.ContentType)
        };
    }

    public EmulatorResponse Handle(EmulatorRequest request)
    {
        lock (gate)
        {
            var path = request.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            return (request.Method, path) switch
            {
                ("POST", ["v1", "oauth2", "token"]) => Token(request),
                ("GET", ["checkoutnow"]) => ApprovalPage(Query(request.Query, "token")),
                ("POST", ["checkoutnow"]) => Decide(Query(request.Body, "token"), Query(request.Body, "decision")),
                // Test controls. PayPal has no such routes.
                ("GET", ["__emulator", "orders"]) => Json(200, new JsonArray([.. orders.Values.Select(OrderJson)])),
                ("POST", ["__emulator", "orders", var id, "approve"]) => Approve(id, decline: false),
                ("POST", ["__emulator", "orders", var id, "notifications", var type]) => Notification(id, type, request.Body),
                _ when Client(request) is not { } client => Error(401, "AUTHENTICATION_FAILURE"),
                ("POST", ["v2", "checkout", "orders"]) => Create(Client(request)!, request),
                ("GET", ["v2", "checkout", "orders", var id]) => Find(Client(request)!, id) is { } order
                    ? Json(200, OrderJson(order)) : Error(404, "RESOURCE_NOT_FOUND"),
                ("POST", ["v2", "checkout", "orders", var id, "capture"]) => Capture(Client(request)!, id, request),
                ("POST", ["v1", "notifications", "verify-webhook-signature"]) => Verify(request.Body),
                _ => Error(404, "RESOURCE_NOT_FOUND")
            };
        }
    }

    /// <summary>Approves an order as its buyer would.</summary>
    public void Approve(string orderId) => Approve(orderId, decline: false);

    /// <summary>Approves an order with funding that will be declined.</summary>
    public void ApproveWithDeclinedFunding(string orderId) => Approve(orderId, decline: true);

    /// <summary>
    /// Builds a signed notification for an order. A refund of less than the whole amount is a partial refund.
    /// </summary>
    public EmulatorNotification Notify(string orderId, string eventType, string webhookId, decimal? refundAmount = null)
    {
        lock (gate)
        {
            var order = orders[orderId];
            var eventId = "WH-" + Id();
            JsonObject resource;
            if (eventType == "CHECKOUT.ORDER.APPROVED")
                resource = OrderJson(order);
            else if (eventType == "PAYMENT.CAPTURE.REFUNDED")
                resource = new JsonObject
                {
                    ["id"] = Id(),
                    ["custom_id"] = order.CustomId,
                    ["amount"] = Amount(order.Currency, refundAmount?.ToString("0.00", CultureInfo.InvariantCulture) ?? order.Value),
                    ["links"] = new JsonArray(Link("up", new Uri(BaseAddress, "/v2/payments/captures/" + order.CaptureId)))
                };
            else
                resource = new JsonObject
                {
                    ["id"] = order.CaptureId ?? Id(),
                    ["custom_id"] = order.CustomId,
                    ["amount"] = Amount(order.Currency, order.Value),
                    ["supplementary_data"] = new JsonObject { ["related_ids"] = new JsonObject { ["order_id"] = order.Id } }
                };
            var body = new JsonObject { ["id"] = eventId, ["event_type"] = eventType, ["resource"] = resource }.ToJsonString();
            var transmission = Id();
            var time = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            return new(body, new Dictionary<string, string>
            {
                ["PayPal-Auth-Algo"] = "SHA256withRSA",
                ["PayPal-Cert-Url"] = new Uri(BaseAddress, "/certificate").AbsoluteUri,
                ["PayPal-Transmission-Id"] = transmission,
                ["PayPal-Transmission-Time"] = time,
                ["PayPal-Transmission-Sig"] = Sign(transmission, time, webhookId, body)
            });
        }
    }

    private EmulatorResponse Notification(string orderId, string type, string body)
    {
        var input = JsonNode.Parse(body.Length == 0 ? "{}" : body)!;
        var notification = Notify(orderId, type, (string?)input["webhookId"] ?? "", (decimal?)input["refundAmount"]);
        var headers = new JsonObject();
        foreach (var (name, value) in notification.Headers) headers[name] = value;
        return Json(200, new JsonObject { ["body"] = notification.Body, ["headers"] = headers });
    }

    private string Sign(string transmission, string time, string webhookId, string body) => Convert.ToBase64String(
        HMACSHA256.HashData(signingKey, Encoding.UTF8.GetBytes($"{transmission}|{time}|{webhookId}|{body}")));

    private EmulatorResponse Verify(string request)
    {
        // The event is the last property, and is compared byte for byte as PayPal requires.
        const string marker = "\"webhook_event\":";
        var start = request.IndexOf(marker, StringComparison.Ordinal);
        var input = JsonNode.Parse(request)!;
        var valid = start >= 0 && (string?)input["transmission_sig"] == Sign((string)input["transmission_id"]!,
            (string)input["transmission_time"]!, (string)input["webhook_id"]!, request[(start + marker.Length)..^1]);
        return Json(200, new JsonObject { ["verification_status"] = valid ? "SUCCESS" : "FAILURE" });
    }

    private EmulatorResponse Token(EmulatorRequest request)
    {
        var authorization = request.Header("Authorization");
        if (authorization?.StartsWith("Basic ", StringComparison.Ordinal) != true) return Error(401, "invalid_client");
        var parts = Encoding.UTF8.GetString(Convert.FromBase64String(authorization[6..])).Split(':', 2);
        if (parts.Length != 2 || !parts[0].StartsWith("emulator-", StringComparison.Ordinal) || parts[1] != ClientSecret)
            return Error(401, "invalid_client");
        var token = "token-" + Id();
        tokens[token] = parts[0];
        return Json(200, new JsonObject { ["access_token"] = token, ["token_type"] = "Bearer", ["expires_in"] = 3600 });
    }

    private string? Client(EmulatorRequest request) =>
        request.Header("Authorization") is { } value && value.StartsWith("Bearer ", StringComparison.Ordinal)
            ? tokens.GetValueOrDefault(value[7..]) : null;

    private Order? Find(string client, string id) => orders.TryGetValue(id, out var order) && order.Client == client ? order : null;

    private EmulatorResponse Create(string client, EmulatorRequest request)
    {
        var key = request.Header("PayPal-Request-Id") is { } requestId ? client + "|" + requestId : null;
        if (key is not null && created.TryGetValue(key, out var existing)) return Json(200, OrderJson(orders[existing]));
        var input = JsonNode.Parse(request.Body);
        var unit = input?["purchase_units"]?[0];
        var currency = (string?)unit?["amount"]?["currency_code"];
        var value = (string?)unit?["amount"]?["value"];
        var context = input?["payment_source"]?["paypal"]?["experience_context"];
        if ((string?)input?["intent"] != "CAPTURE" || currency is null || value is null
            || !decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) || amount <= 0
            || currency is "HUF" or "JPY" or "TWD" && value.Contains('.')
            || ((string?)unit?["custom_id"])?.Length > 127 || ((string?)unit?["description"])?.Length > 127)
            return Error(422, "INVALID_REQUEST");
        var order = new Order(Id(), client, (string?)unit?["custom_id"] ?? "", (string?)unit?["description"] ?? "",
            currency, value, (string?)context?["return_url"] ?? "", (string?)context?["cancel_url"] ?? "");
        orders[order.Id] = order;
        if (key is not null) created[key] = order.Id;
        return Json(201, OrderJson(order));
    }

    private EmulatorResponse Capture(string client, string id, EmulatorRequest request)
    {
        if (Find(client, id) is not { } order) return Error(404, "RESOURCE_NOT_FOUND");
        var requestId = request.Header("PayPal-Request-Id");
        if (order.CaptureId is not null)
            return requestId == order.CaptureRequest ? Json(201, OrderJson(order)) : Error(422, "ORDER_ALREADY_CAPTURED");
        if (order.Status != "APPROVED") return Error(422, "ORDER_NOT_APPROVED");
        if (order.Decline)
        {
            order.Decline = false;
            order.Status = "PAYER_ACTION_REQUIRED";
            return Error(422, "INSTRUMENT_DECLINED");
        }
        order.Status = "COMPLETED";
        order.CaptureId = Id();
        order.CaptureRequest = requestId;
        Captures++;
        if (LoseCaptureResponses > 0)
        {
            LoseCaptureResponses--;
            return Error(500, "INTERNAL_SERVER_ERROR");
        }
        return Json(201, OrderJson(order));
    }

    private EmulatorResponse Approve(string id, bool decline)
    {
        if (!orders.TryGetValue(id, out var order) || order.CaptureId is not null) return Error(404, "RESOURCE_NOT_FOUND");
        order.Status = "APPROVED";
        order.Decline = decline;
        return Json(200, OrderJson(order));
    }

    private EmulatorResponse ApprovalPage(string id)
    {
        if (!orders.TryGetValue(id, out var order)) return new(404, "Unknown order.", "text/plain");
        var encode = System.Text.Encodings.Web.HtmlEncoder.Default;
        return new(200, $$"""
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8"><title>PayPal emulator</title>
            <style>body{font-family:system-ui;max-width:28rem;margin:4rem auto;padding:1rem}button{padding:.6rem 1rem;margin:.25rem}</style></head>
            <body><h1>PayPal emulator</h1>
            <p>No money moves. This stands in for PayPal's approval page in development.</p>
            <p><strong>{{encode.Encode(order.Value)}} {{encode.Encode(order.Currency)}}</strong> · {{encode.Encode(order.Description)}}</p>
            <form method="post" action="/checkoutnow"><input type="hidden" name="token" value="{{encode.Encode(order.Id)}}">
            <button name="decision" value="approve">Approve payment</button>
            <button name="decision" value="decline">Approve with a card that is declined</button>
            <button name="decision" value="cancel">Cancel</button></form></body></html>
            """, "text/html; charset=utf-8");
    }

    private EmulatorResponse Decide(string id, string decision)
    {
        if (!orders.TryGetValue(id, out var order)) return new(404, "Unknown order.", "text/plain");
        var back = decision == "cancel" ? order.CancelUrl : order.ReturnUrl;
        if (decision != "cancel") Approve(id, decision == "decline");
        back += (back.Contains('?') ? "&" : "?") + "token=" + Uri.EscapeDataString(id) + "&PayerID=EMULATORBUYER";
        return new(303, "", "text/plain", back);
    }

    private JsonObject OrderJson(Order order)
    {
        var unit = new JsonObject
        {
            ["custom_id"] = order.CustomId,
            ["amount"] = Amount(order.Currency, order.Value)
        };
        if (order.CaptureId is not null)
            unit["payments"] = new JsonObject
            {
                ["captures"] = new JsonArray(new JsonObject
                {
                    ["id"] = order.CaptureId,
                    ["status"] = "COMPLETED",
                    ["custom_id"] = order.CustomId,
                    ["amount"] = Amount(order.Currency, order.Value)
                })
            };
        return new JsonObject
        {
            ["id"] = order.Id,
            ["status"] = order.Status,
            ["purchase_units"] = new JsonArray(unit),
            ["links"] = new JsonArray(Link("payer-action", new Uri(BaseAddress, "/checkoutnow?token=" + order.Id)))
        };
    }

    private static JsonObject Amount(string currency, string value) => new() { ["currency_code"] = currency, ["value"] = value };

    private static JsonObject Link(string relation, Uri address) => new() { ["rel"] = relation, ["href"] = address.AbsoluteUri };

    private static EmulatorResponse Json(int status, JsonNode body) => new(status, body.ToJsonString());

    private static EmulatorResponse Error(int status, string issue) => Json(status, new JsonObject
    {
        ["name"] = status == 422 ? "UNPROCESSABLE_ENTITY" : issue,
        ["details"] = new JsonArray(new JsonObject { ["issue"] = issue })
    });

    private static string Id() => Convert.ToHexString(RandomNumberGenerator.GetBytes(9));

    private static string Query(string encoded, string name)
    {
        foreach (var field in encoded.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = field.Split('=', 2);
            if (pair.Length == 2 && pair[0] == name) return Uri.UnescapeDataString(pair[1].Replace('+', ' '));
        }
        return "";
    }

    private sealed class Order(string id, string client, string customId, string description, string currency, string value,
        string returnUrl, string cancelUrl)
    {
        public string Id { get; } = id;
        public string Client { get; } = client;
        public string CustomId { get; } = customId;
        public string Description { get; } = description;
        public string Currency { get; } = currency;
        public string Value { get; } = value;
        public string ReturnUrl { get; } = returnUrl;
        public string CancelUrl { get; } = cancelUrl;
        public string Status { get; set; } = "PAYER_ACTION_REQUIRED";
        public bool Decline { get; set; }
        public string? CaptureId { get; set; }
        public string? CaptureRequest { get; set; }
    }
}
