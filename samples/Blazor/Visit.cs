using System.Text.Json.Serialization;

namespace Omny.Sample.Blazor;

public sealed record Visit(string Id, string Name);
public sealed record BrowserSession(bool Authenticated, string? UserId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Visit[]))]
[JsonSerializable(typeof(BrowserSession))]
internal partial class BrowserJson : JsonSerializerContext;
