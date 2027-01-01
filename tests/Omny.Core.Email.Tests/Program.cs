using System.Net;
using System.Text;
using System.Text.Json;
using Amazon.CognitoIdentityProvider;
using Amazon.Runtime;
using Amazon.SimpleEmailV2;
using Omny.Core.Email;
using Omny.Core.Email.Ses;
using Omny.Core.Tenancy;
using Omny.Core.Tenancy.Cognito;

var message = new EmailMessage("reader@example.test", "Status – update", "Plain text", "<p>Rich text</p>", "writer@example.test");

var captured = new CapturedEmailSender(capacity: 2);
Check(await captured.SendAsync(message, default) == EmailOutcome.Captured, "The local sender claimed a real delivery.");
await captured.SendAsync(message with { Subject = "second" }, default);
await captured.SendAsync(message with { Subject = "third" }, default);
Check(captured.Messages.Select(item => item.Subject).SequenceEqual(["second", "third"]),
    "The local sender did not keep only its most recent messages.");
Console.WriteLine("PASS local email capture");

try
{
    await new UnconfiguredEmailSender().SendAsync(message, default);
    throw new InvalidOperationException("An unconfigured sender accepted a message.");
}
catch (EmailRejectedException) { }
Console.WriteLine("PASS unconfigured email delivery is reported");

using var listener = new HttpListener();
var port = FreePort();
listener.Prefixes.Add($"http://127.0.0.1:{port}/");
listener.Start();
using var client = new AmazonSimpleEmailServiceV2Client(new BasicAWSCredentials("test", "test"),
    new AmazonSimpleEmailServiceV2Config { ServiceURL = $"http://127.0.0.1:{port}", AuthenticationRegion = "us-east-1", MaxErrorRetry = 0 });
var sender = new SesEmailSender(client, "sender@example.test");

var accepted = ServeAsync(200, """{"MessageId":"accepted"}""", null);
Check(await sender.SendAsync(message, default) == EmailOutcome.Sent, "An accepted message was not reported as sent.");
using (var request = JsonDocument.Parse(await accepted))
{
    var root = request.RootElement;
    var simple = root.GetProperty("Content").GetProperty("Simple");
    Check(root.GetProperty("FromEmailAddress").GetString() == "sender@example.test"
        && root.GetProperty("Destination").GetProperty("ToAddresses")[0].GetString() == message.To
        && root.GetProperty("ReplyToAddresses")[0].GetString() == message.ReplyTo
        && simple.GetProperty("Subject").GetProperty("Data").GetString() == message.Subject
        && simple.GetProperty("Body").GetProperty("Text").GetProperty("Data").GetString() == message.TextBody
        && simple.GetProperty("Body").GetProperty("Html").GetProperty("Data").GetString() == message.HtmlBody,
        "The provider request changed the message.");
}
Console.WriteLine("PASS SES accepts the complete message");

var rejected = ServeAsync(400, """{"message":"Email address is not verified."}""", "MessageRejected");
try
{
    await sender.SendAsync(message, default);
    throw new InvalidOperationException("A rejected message was reported as sent.");
}
catch (EmailRejectedException error)
{
    Check(error.Message.Contains("not verified", StringComparison.Ordinal), "The rejection lost the provider's reason.");
}
await rejected;

var unavailable = ServeAsync(500, """{"message":"Try again."}""", "InternalFailure");
try
{
    await sender.SendAsync(message, default);
    throw new InvalidOperationException("A provider outage was reported as sent.");
}
catch (AmazonSimpleEmailServiceV2Exception) { }
await unavailable;
Console.WriteLine("PASS SES separates permanent rejection from a retryable outage");

using var users = new AmazonCognitoIdentityProviderClient(new BasicAWSCredentials("test", "test"),
    new AmazonCognitoIdentityProviderConfig { ServiceURL = $"http://127.0.0.1:{port}", AuthenticationRegion = "us-east-1", MaxErrorRetry = 0 });
var accounts = new CognitoSignInAccounts(users, "pool_1", new TestOidc());
var created = ServeAsync(200, """{"User":{"Username":"1"}}""", null);
Check(await accounts.EnsureAsync(new("shared"), "reader@example.test", default), "An account in the managed pool was not created.");
using (var request = JsonDocument.Parse(await created))
{
    var root = request.RootElement;
    Check(root.GetProperty("UserPoolId").GetString() == "pool_1" && root.GetProperty("Username").GetString() == "reader@example.test"
        && root.GetProperty("MessageAction").GetString() == "SUPPRESS" && !root.TryGetProperty("TemporaryPassword", out _)
        && root.GetProperty("UserAttributes").EnumerateArray().Any(item => item.GetProperty("Name").GetString() == "email_verified"
            && item.GetProperty("Value").GetString() == "true"), "The account must have a verified email and no password.");
}
var existing = ServeAsync(400, """{"message":"User account already exists"}""", "UsernameExistsException");
Check(await accounts.EnsureAsync(new("shared"), "reader@example.test", default), "An account that exists is enough.");
await existing;
Check(!await accounts.EnsureAsync(new("own"), "reader@example.test", default)
    && !await accounts.EnsureAsync(new("none"), "reader@example.test", default), "Other identity providers keep their own accounts.");
Console.WriteLine("PASS invited people get an account only in the managed user pool");

async Task<string> ServeAsync(int status, string response, string? errorType)
{
    var context = await listener.GetContextAsync();
    using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
    var body = await reader.ReadToEndAsync();
    context.Response.StatusCode = status;
    context.Response.ContentType = "application/json";
    if (errorType is not null)
        context.Response.Headers["x-amzn-ErrorType"] = errorType;
    await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(response));
    context.Response.Close();
    return body;
}

static int FreePort()
{
    using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
    probe.Start();
    return ((IPEndPoint)probe.LocalEndpoint).Port;
}

static void Check(bool condition, string failure)
{
    if (!condition)
        throw new InvalidOperationException(failure);
}

sealed class TestOidc : ITenantOidcProvider
{
    public ValueTask<TenantOidc?> FindAsync(Tenant tenant, CancellationToken cancellationToken) => ValueTask.FromResult(tenant.Id switch
    {
        "shared" => new TenantOidc(new("https://identity.example.test/pool_1"), "client"),
        "own" => new TenantOidc(new("https://login.example.test"), "client"),
        _ => null
    });
}
