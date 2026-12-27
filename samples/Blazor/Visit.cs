using System.Text.Json.Serialization;

namespace Omny.Sample.Blazor;

public sealed record Visit(string Id, string Name);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Visit[]))]
internal partial class BrowserJson : JsonSerializerContext;
