using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Omny.Core.AspNet;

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

static async Task<string?> ServeOneRequestAsync(TcpListener listener)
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
    if (requestLine is null)
        throw new InvalidOperationException("No HTTP request arrived at the configured OIDC connect host.");

    var response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
    await stream.WriteAsync(response);
    return host;
}
