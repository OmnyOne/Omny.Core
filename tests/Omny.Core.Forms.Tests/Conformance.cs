using System.Text.Json;
using Omny.Core.Forms;

/// <summary>Runs tests/forms/conformance.json, which the TypeScript suite also runs.</summary>
internal static class Conformance
{
    public static int Run()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "conformance.json")));
        var cases = document.RootElement;
        var count = 0;

        foreach (var item in cases.GetProperty("answers").EnumerateArray())
        {
            var fields = Fields(item, "fields");
            var answers = Answers(item.GetProperty("answers"));
            var options = item.GetProperty("options").EnumerateObject().ToDictionary(entry => entry.Name,
                entry => (IReadOnlyList<FormOption>)entry.Value.Deserialize(FormJson.Default.FormOptionArray)!);
            Same(item, item.GetProperty("enabled").EnumerateArray().Select(id => id.GetString()!), FormRules.EnabledFields(fields, answers));
            Same(item, Errors(item), Rows(FormRules.ValidateAnswers(fields, answers, options)));
            count++;
        }
        foreach (var item in cases.GetProperty("changes").EnumerateArray())
        {
            var value = item.GetProperty("value");
            var result = FormRules.ChangeAnswer(Fields(item, "fields"), Answers(item.GetProperty("answers")),
                item.GetProperty("field").GetString()!, value.ValueKind switch
                {
                    JsonValueKind.Null => null,
                    JsonValueKind.String => value.GetString()!,
                    _ => value.GetBoolean()
                });
            Same(item, Rows(Answers(item.GetProperty("result"))), Rows(result));
            count++;
        }
        foreach (var item in cases.GetProperty("definitions").EnumerateArray())
        {
            Same(item, Errors(item), Rows(FormRules.ValidateFields(Fields(item, "fields"))));
            count++;
        }
        foreach (var item in cases.GetProperty("edits").EnumerateArray())
        {
            var current = new FormDefinition
            {
                Id = "f", Version = 1, Title = "F", Fields = Fields(item, "current"),
                EditorFieldTypes = [.. item.GetProperty("editorFieldTypes").EnumerateArray().Select(type => type.GetString()!)]
            };
            Same(item, Errors(item), Rows(FormRules.ValidateEdit(current, Fields(item, "proposed"))));
            count++;
        }
        return count;
    }

    private static IReadOnlyList<FormField> Fields(JsonElement item, string name) =>
        FormJson.ReadEdit($$"""{"baseVersion":1,"fields":{{item.GetProperty(name).GetRawText()}}}""").Fields;

    private static Dictionary<string, FormValue> Answers(JsonElement answers) =>
        JsonSerializer.Deserialize($$"""{"answers":{{answers.GetRawText()}}}""", FormJson.Default.FormOptionsRequest)!
            .Answers.ToDictionary(answer => answer.Key, answer => answer.Value!);

    private static IEnumerable<string> Errors(JsonElement item) =>
        item.GetProperty("errors").EnumerateArray().Select(row => string.Join('|', row.EnumerateArray().Select(part => part.GetString())));

    private static IEnumerable<string> Rows(IEnumerable<FormError> errors) =>
        errors.Select(error => $"{error.FieldId}|{error.Code}|{error.Message}");

    private static IEnumerable<string> Rows(IReadOnlyDictionary<string, FormValue> answers) =>
        answers.Select(answer => $"{answer.Key}={answer.Value.Text ?? answer.Value.Checked.ToString()}").Order();

    private static void Same(JsonElement item, IEnumerable<string> expected, IEnumerable<string> actual)
    {
        if (!expected.SequenceEqual(actual))
            throw new InvalidOperationException($"{item.GetProperty("name")}:\n  expected {string.Join("; ", expected)}\n  actual   {string.Join("; ", actual)}");
    }
}
