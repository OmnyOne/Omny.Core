using System.Net;
using System.Security.Cryptography;
using System.Text;
using Omny.Core.Payments;

var settings = new Dictionary<string, string>
{
    ["OMNY_STRIPE_SECRET_KEY"] = "sk_test",
    ["OMNY_STRIPE_WEBHOOK_SECRET"] = "whsec_test",
    ["OMNY_STRIPE_PRICE_ID"] = "price_test"
};
string? Setting(string name) => settings.GetValueOrDefault(name);
var fake = new FakeStripe();
IPaymentProvider Provider() => PaymentProviders.Create(Setting, new HttpClient(fake));
var checkout = new SubscriptionCheckout("account-1", null, "https://app.example.test/done", "https://app.example.test/back");

Require(Provider() is { Name: "stripe", CanCharge: true, Tax: null }, "Stripe is the default provider, without tax.");
Require(await Provider().CreateCheckoutAsync(checkout, default) == "https://pay.example.test/1", "Checkout returns the provider's page.");
Require(fake.Requests.Count == 1 && fake.Requests[0].Body.Contains("payment_method_collection=if_required")
    && !fake.Requests[0].Body.Contains("tax_rates"), "An untaxed checkout asks for no rate.");

settings["OMNY_PAYMENTS_TAX_PERCENT"] = "13";
settings["OMNY_PAYMENTS_TAX_NAME"] = "HST";
var taxed = Provider();
Require(taxed.Tax!.Description == "Includes 13% HST", "Tax is inclusive unless configured otherwise.");
fake.Requests.Clear();
await taxed.CreateCheckoutAsync(checkout, default);
await taxed.CreateCheckoutAsync(checkout, default);
Require(fake.Requests.Count(request => request.Path == "/v1/tax_rates" && request.Method == "POST") == 1, "A missing rate is created once.");
Require(fake.Requests[^1].Body.Contains("default_tax_rates%5D%5B0%5D=txr_new"), "The subscription carries the rate.");

fake.Requests.Clear();
fake.Rates = """[{"id":"txr_added","percentage":13,"inclusive":false,"display_name":"HST"},{"id":"txr_found","percentage":13.0,"inclusive":true,"display_name":"HST"}]""";
await Provider().CreateCheckoutAsync(checkout, default);
Require(fake.Requests.All(request => request.Path != "/v1/tax_rates" || request.Method == "GET")
    && fake.Requests[^1].Body.Contains("txr_found"), "A matching rate is reused, and one that differs is not.");

fake.Fails = "/v1/tax_rates";
fake.Requests.Clear();
Require(await Provider().CreateCheckoutAsync(checkout, default) is null
    && fake.Requests.All(request => request.Path != "/v1/checkout/sessions"), "Nothing is sold untaxed when the rate cannot be set up.");

foreach (var bad in new[] { "-1", "101", "ten", "1.00001" })
{
    settings["OMNY_PAYMENTS_TAX_PERCENT"] = bad;
    try { Provider(); Require(false, $"A tax of {bad} must be refused."); }
    catch (InvalidOperationException) { }
}
settings["OMNY_PAYMENTS_TAX_PERCENT"] = "0";
Require(Provider().Tax is null, "Zero means no tax.");

var paid = """{"type":"checkout.session.completed","created":50,"data":{"object":{"metadata":{"reference":"account-1"},"payment_status":"no_payment_required","subscription":"sub_1","customer":"cus_1"}}}""";
var read = Read(paid);
Require(read.Subscription == new SubscriptionEvent("account-1", SubscriptionState.Active, "sub_1", "cus_1", 50), "A zero total activates.");
Require(!Read(paid, secret: "wrong").IsAuthentic, "Another secret is refused.");
Require(!Read(paid, age: 600).IsAuthentic, "An old signature is refused.");
Require(Read(paid.Replace("no_payment_required", "unpaid")) is { IsAuthentic: true, Subscription: null }, "An unpaid checkout changes nothing.");
var cancelled = """{"type":"customer.subscription.deleted","created":60,"data":{"object":{"id":"sub_1","status":"canceled","metadata":{"reference":"account-1"}}}}""";
Require(Read(cancelled).Subscription!.State == SubscriptionState.Suspended, "A cancellation suspends.");

Console.WriteLine("Payment checks passed.");

PaymentNotification Read(string body, string secret = "whsec_test", int age = 0)
{
    var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - age;
    var signature = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{time}.{body}")));
    return Provider().ReadNotification(body, name => name == "Stripe-Signature" ? $"t={time},v1={signature}" : null);
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

internal sealed class FakeStripe : HttpMessageHandler
{
    public List<(string Method, string Path, string Body)> Requests { get; } = [];
    public string Rates = "[]";
    public string? Fails;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        Requests.Add((request.Method.Method, path, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
        if (path == Fails) return new(HttpStatusCode.Forbidden) { Content = new StringContent("{}") };
        var body = path == "/v1/tax_rates"
            ? request.Method == HttpMethod.Get ? $$"""{"data":{{Rates}}}""" : """{"id":"txr_new"}"""
            : """{"url":"https://pay.example.test/1"}""";
        return new(HttpStatusCode.OK) { Content = new StringContent(body) };
    }
}
