using System.Text.Json.Serialization;

namespace Omny.Sample.Forms.Blazor;

public sealed class SessionInput
{
    public string AgeGroup { get; set; } = "";
    public string Location { get; set; } = "";
    public string Time { get; set; } = "";
}

public sealed record ProgramInput(string Name, IReadOnlyList<SessionInput> Sessions);
public sealed record ProgramSummary(string Id, string Name);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ProgramInput))]
[JsonSerializable(typeof(ProgramSummary[]))]
internal sealed partial class SampleJson : JsonSerializerContext;
