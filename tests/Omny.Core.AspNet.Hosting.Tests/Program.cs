using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.IdentityModel.Protocols;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Omny.Core.AspNet;
using Omny.Core.Telemetry;

using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
var port = ((IPEndPoint)listener.LocalEndpoint).Port;
var acceptedHost = ServeOneRequestAsync(listener);

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
builder.Configuration["OMNY_OIDC_CONNECT_HOST"] = "127.0.0.1";
builder.AddOmnyAspNetCore();
await using var app = builder.Build();
var client = app.Services.GetRequiredService<IHttpClientFactory>().CreateClient("omny-oidc");
var body = await client.GetStringAsync($"http://issuer-name.invalid:{port}/.well-known/openid-configuration");
var hostHeader = await acceptedHost;

if (body != "ok" || hostHeader != $"issuer-name.invalid:{port}")
    throw new InvalidOperationException($"OIDC connect routing changed the request identity or response: {hostHeader}, {body}.");

Console.WriteLine("PASS OIDC transport connects through the configured host while preserving the issuer request host");

using var key = RSA.Create(2048);
var certificateRequest = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
var subjectAlternativeNames = new SubjectAlternativeNameBuilder();
subjectAlternativeNames.AddDnsName("localhost");
certificateRequest.CertificateExtensions.Add(subjectAlternativeNames.Build());
using var certificate = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
using var tlsListener = new TcpListener(IPAddress.Loopback, 0);
tlsListener.Start();
var tlsPort = ((IPEndPoint)tlsListener.LocalEndpoint).Port;
var tlsAcceptedHost = ServeOneTlsRequestAsync(tlsListener, certificate);
var tlsBuilder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
tlsBuilder.Configuration["OMNY_OIDC_CONNECT_HOST"] = "127.0.0.1";
tlsBuilder.Configuration["OMNY_OIDC_ALLOW_LOOPBACK_TLS"] = "true";
tlsBuilder.AddOmnyAspNetCore();
await using var tlsApp = tlsBuilder.Build();
var tlsClient = tlsApp.Services.GetRequiredService<IHttpClientFactory>().CreateClient("omny-oidc");
var tlsBody = await new HttpDocumentRetriever(tlsClient).GetDocumentAsync(
    $"https://localhost:{tlsPort}/.well-known/openid-configuration", CancellationToken.None);
var tlsHost = await tlsAcceptedHost;
if (tlsBody != "ok" || tlsHost != $"localhost:{tlsPort}")
    throw new InvalidOperationException($"Loopback TLS OIDC transport failed: {tlsHost}, {tlsBody}.");

Console.WriteLine("PASS OIDC metadata retrieval uses the configured transport and permits untrusted TLS only for loopback issuers");

Environment.SetEnvironmentVariable("OMNY_TRACE_SAMPLING_RATE", "1");
Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT", "http://127.0.0.1:1");
Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_PROTOCOL", "http/protobuf");
Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", $"http://127.0.0.1:{port}/custom/traces");
var traceHost = ServeOneRequestAsync(listener, "POST /custom/traces ");
using (OmnyTracing.CreateOmnyTracer("tests"))
using (var source = new ActivitySource("Omny.Tests"))
{
    source.StartActivity("traced")?.Dispose();
}
if (await traceHost.WaitAsync(TimeSpan.FromSeconds(5)) != $"127.0.0.1:{port}")
    throw new InvalidOperationException("Traces were not sent to their own endpoint.");

Console.WriteLine("PASS the traces endpoint overrides the endpoint shared by all signals");

static async Task<string?> ServeOneRequestAsync(TcpListener listener, string expectedStart = "GET ")
{
    using var client = await listener.AcceptTcpClientAsync();
    await using var stream = client.GetStream();
    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
    var requestLine = await reader.ReadLineAsync();
    string? host = null;
    while (await reader.ReadLineAsync() is { Length: > 0 } line)
    {
        if (line.StartsWith("Host: ", StringComparison.OrdinalIgnoreCase))
            host = line[6..].Trim();
    }
    if (requestLine?.StartsWith(expectedStart, StringComparison.Ordinal) != true)
        throw new InvalidOperationException($"Expected a request starting with '{expectedStart}', received '{requestLine}'.");

    var response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
    await stream.WriteAsync(response);
    return host;
}

static async Task<string?> ServeOneTlsRequestAsync(TcpListener listener, X509Certificate2 certificate)
{
    using var client = await listener.AcceptTcpClientAsync();
    await using var stream = new SslStream(client.GetStream());
    await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
    {
        ServerCertificate = certificate,
        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
        CertificateRevocationCheckMode = X509RevocationMode.NoCheck
    });
    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
    var requestLine = await reader.ReadLineAsync();
    string? host = null;
    while (await reader.ReadLineAsync() is { Length: > 0 } line)
    {
        if (line.StartsWith("Host: ", StringComparison.OrdinalIgnoreCase))
            host = line[6..].Trim();
    }
    if (requestLine is null)
        throw new InvalidOperationException("No HTTPS request arrived at the configured OIDC connect host.");

    var response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
    await stream.WriteAsync(response);
    return host;
}
