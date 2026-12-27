using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using Omny.Core.Routing;

namespace Omny.Core.WebAssembly;

/// <summary>Transport-neutral request and response types for a WebAssembly function export.</summary>
public sealed record WasmHttpRequest(string Method, string Url, Dictionary<string, string[]> Headers, byte[] Body);
public sealed record WasmHttpResponse(int Status, Dictionary<string, string[]> Headers, byte[] Body);

/// <summary>Adapts portable HTTP data to the routing tree, preserving binary bodies and header values.</summary>
public sealed class WasmHttpApplication(RouteTree routes)
{
    public async ValueTask<WasmHttpResponse> HandleAsync(WasmHttpRequest input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        using var request = new HttpRequestMessage(new HttpMethod(input.Method), new Uri(input.Url, UriKind.Absolute))
        {
            Content = new ByteArrayContent(input.Body)
        };
        foreach (var (name, values) in input.Headers)
            if (!request.Headers.TryAddWithoutValidation(name, values)) request.Content.Headers.TryAddWithoutValidation(name, values);
        using var response = await routes.HandleAsync(request, cancellationToken);
        var headers = response.Headers.ToDictionary(h => h.Key, h => h.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
        if (response.Content is not null)
            foreach (var header in response.Content.Headers) headers[header.Key] = header.Value.ToArray();
        var body = response.Content is null ? [] : await response.Content.ReadAsByteArrayAsync(cancellationToken);
        return new((int)response.StatusCode, headers, body);
    }

    // Retained as a portable JSON adapter. The component export uses the typed overload and byte arrays directly.
    public async ValueTask<string> HandleAsync(string requestJson, CancellationToken cancellationToken = default)
    {
        RequestEnvelope input;
        byte[] body;
        try
        {
            input = JsonSerializer.Deserialize(requestJson, HttpEnvelopeJsonContext.Default.RequestEnvelope)
                ?? throw new JsonException("A request object is required.");
            if (string.IsNullOrWhiteSpace(input.Method) || string.IsNullOrWhiteSpace(input.Url) || input.Headers is null
                || input.Headers.Any(h => h.Value is null)) throw new JsonException("Method, URL, and headers are required.");
            _ = new HttpMethod(input.Method);
            _ = new Uri(input.Url, UriKind.Absolute);
            body = input.BodyBase64 is null ? [] : Convert.FromBase64String(input.BodyBase64);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or FormatException)
        {
            return JsonSerializer.Serialize(new ResponseEnvelope(400, new(), Convert.ToBase64String("Invalid request envelope."u8)),
                HttpEnvelopeJsonContext.Default.ResponseEnvelope);
        }
        var response = await HandleAsync(new WasmHttpRequest(input.Method, input.Url, input.Headers, body), cancellationToken);
        return JsonSerializer.Serialize(new ResponseEnvelope(response.Status, response.Headers, Convert.ToBase64String(response.Body)),
            HttpEnvelopeJsonContext.Default.ResponseEnvelope);
    }
}

internal sealed record RequestEnvelope(string Method, string Url, Dictionary<string, string[]> Headers, string? BodyBase64);
internal sealed record ResponseEnvelope(int Status, Dictionary<string, string[]> Headers, string BodyBase64);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(RequestEnvelope))]
[JsonSerializable(typeof(ResponseEnvelope))]
internal partial class HttpEnvelopeJsonContext : JsonSerializerContext;
