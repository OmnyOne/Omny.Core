using System.Text.Json;
using System.Text.Json.Serialization;

namespace Omny.Core.Forms;

// The JSON contract shared with @omny/forms (TypeScript). Change both sides and tests/forms/conformance.json together.

public static class FormFieldTypes
{
    public const string ShortText = "shortText";
    public const string LongText = "longText";
    public const string Checkbox = "checkbox";
    public const string Select = "select";
    /// <summary>Read-only text.</summary>
    public const string Content = "content";

    public static IReadOnlyList<string> All { get; } = [ShortText, LongText, Checkbox, Select, Content];
}

// Source-generated JSON sets init properties that the JSON omits to null, so required values restore their defaults.

public sealed record FormOption
{
    public string Value { get; init => field = value ?? ""; } = "";
    public string Label { get; init => field = value ?? ""; } = "";

    public FormOption() { }
    public FormOption(string value, string label) => (Value, Label) = (value, label);
}

/// <summary>Options supplied by the application at run time, based on the answers to earlier fields.</summary>
public sealed record FormOptionsFrom
{
    public string Source { get; init => field = value ?? ""; } = "";
    public IReadOnlyList<string> DependsOn { get; init => field = value ?? []; } = [];

    public FormOptionsFrom() { }
    public FormOptionsFrom(string source, params string[] dependsOn) => (Source, DependsOn) = (source, dependsOn);
}

public sealed record FormCondition
{
    public string? Field { get; init; }
    public string? Op { get; init; }
    public FormValue? Value { get; init; }
    public IReadOnlyList<FormCondition>? All { get; init; }
    public IReadOnlyList<FormCondition>? Any { get; init; }

    public static FormCondition Answered(string field) => new() { Field = field, Op = "answered" };
    public static FormCondition Equal(string field, FormValue value) => new() { Field = field, Op = "equals", Value = value };
    public static FormCondition NotEqual(string field, FormValue value) => new() { Field = field, Op = "notEquals", Value = value };
}

public sealed record FormField
{
    public string Id { get; init => field = value ?? ""; } = "";
    /// <summary>One of <see cref="FormFieldTypes"/>. An unknown type is a reported error, not a parse failure.</summary>
    public string Type { get; init => field = value ?? ""; } = "";
    public string Label { get; init => field = value ?? ""; } = "";
    public string? Help { get; init; }
    /// <summary>The read-only text of a content field.</summary>
    public string? Text { get; init; }
    public bool Required { get; init; }
    public int? MinLength { get; init; }
    public int? MaxLength { get; init; }
    public IReadOnlyList<FormOption>? Options { get; init; }
    public FormOptionsFrom? OptionsFrom { get; init; }
    /// <summary>The field stays disabled, and accepts no answer, until this is true.</summary>
    public FormCondition? EnabledWhen { get; init; }
    /// <summary>Set by the application: editors cannot change or remove the field.</summary>
    public bool Locked { get; init; }
    /// <summary>Set by the application: editors cannot move or remove the field, or place anything before it.</summary>
    public bool Pinned { get; init; }
}

public sealed record FormDefinition
{
    public string Id { get; init => field = value ?? ""; } = "";
    public int Version { get; init; }
    public string Title { get; init => field = value ?? ""; } = "";
    /// <summary>The field types that editors may add.</summary>
    public IReadOnlyList<string> EditorFieldTypes { get; init => field = value ?? []; } = [];
    public IReadOnlyList<FormField> Fields { get; init => field = value ?? []; } = [];
}

/// <summary>An answer: text or a checkbox state. Any other JSON value is kept as neither, so validation can report it.</summary>
[JsonConverter(typeof(FormValueConverter))]
public sealed record FormValue
{
    public string? Text { get; private init; }
    public bool? Checked { get; private init; }

    internal static FormValue Unexpected { get; } = new();

    public static implicit operator FormValue(string text) => new() { Text = text };
    public static implicit operator FormValue(bool isChecked) => new() { Checked = isChecked };
}

internal sealed class FormValueConverter : JsonConverter<FormValue>
{
    public override FormValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String: return reader.GetString()!;
            case JsonTokenType.True: return true;
            case JsonTokenType.False: return false;
            default:
                reader.Skip();
                return FormValue.Unexpected;
        }
    }

    public override void Write(Utf8JsonWriter writer, FormValue value, JsonSerializerOptions options)
    {
        if (value.Checked is { } isChecked) writer.WriteBooleanValue(isChecked);
        else if (value.Text is { } text) writer.WriteStringValue(text);
        else throw new JsonException("The form value is neither text nor a checkbox state.");
    }
}

public sealed record FormError(string FieldId, string Code, string Message);

public sealed record FormSubmission(string Id, string FormId, int Version, DateTimeOffset SubmittedAt,
    IReadOnlyDictionary<string, FormValue> Answers);

public sealed record FormEditRequest
{
    [JsonRequired] public int BaseVersion { get; init; }
    [JsonRequired] public IReadOnlyList<FormField> Fields { get; init; } = [];
}

public sealed record FormOptionsRequest
{
    [JsonRequired] public IReadOnlyDictionary<string, FormValue?> Answers { get; init; } = new Dictionary<string, FormValue?>();
}

public sealed record FormSubmitRequest
{
    [JsonRequired] public int Version { get; init; }
    [JsonRequired] public IReadOnlyDictionary<string, FormValue?> Answers { get; init; } = new Dictionary<string, FormValue?>();
}

public sealed record FormSubmitted(string Id);

/// <summary>Source-generated JSON for the contract, usable from Native AOT and WebAssembly.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(FormDefinition))]
[JsonSerializable(typeof(FormSubmission[]))]
[JsonSerializable(typeof(FormEditRequest))]
[JsonSerializable(typeof(FormOptionsRequest))]
[JsonSerializable(typeof(FormSubmitRequest))]
[JsonSerializable(typeof(FormSubmitted))]
[JsonSerializable(typeof(FormOption[]))]
[JsonSerializable(typeof(FormError[]))]
[JsonSerializable(typeof(int[]))]
public sealed partial class FormJson : JsonSerializerContext
{
    /// <summary>Reads an editor's request. Throws <see cref="JsonException"/> when it does not have the contract's shape.</summary>
    public static FormEditRequest ReadEdit(string json)
    {
        var request = JsonSerializer.Deserialize(json, Default.FormEditRequest) ?? throw new JsonException("Expected an object.");
        foreach (var field in request.Fields)
        {
            if (field is null || field.Options?.Contains(null!) == true || field.OptionsFrom?.DependsOn.Contains(null!) == true
                || (field.EnabledWhen is { } condition && !IsComplete(condition)))
                throw new JsonException("A list contains null.");
        }
        return request;
    }

    private static bool IsComplete(FormCondition? condition) =>
        condition is { Value: null } or { Value.Text: not null } or { Value.Checked: not null }
        && (condition.All ?? []).All(IsComplete) && (condition.Any ?? []).All(IsComplete);

    internal static bool AreSame(FormField left, FormField right) => Canonical(left) == Canonical(right);
    private static string Canonical(FormField field) => JsonSerializer.Serialize(field, Default.FormField);
}
