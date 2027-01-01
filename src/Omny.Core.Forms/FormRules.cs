using System.Text.RegularExpressions;

namespace Omny.Core.Forms;

/// <summary>Conditions, validation and edit rules. Keep behavior, order and messages in step with rules.ts.</summary>
public static partial class FormRules
{
    public const int MaximumFields = 200;
    public const int MaximumLabelLength = 500;
    public const int MaximumTextLength = 10_000;
    public const int DefaultShortTextLength = 200;
    public const int DefaultLongTextLength = 4_000;
    public const int MaximumConditionDepth = 5;

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<FormOption>> NoOptions =
        new Dictionary<string, IReadOnlyList<FormOption>>();

    public static bool IsAnswered(FormValue? value) => value?.Checked == true || !IsBlank(value?.Text);

    public static int MaxLengthOf(FormField field) =>
        field.MaxLength ?? (field.Type == FormFieldTypes.LongText ? DefaultLongTextLength : DefaultShortTextLength);

    /// <summary>Returns the IDs of fields that accept an answer.</summary>
    public static IReadOnlySet<string> EnabledFields(IReadOnlyList<FormField> fields, IReadOnlyDictionary<string, FormValue> answers) =>
        Evaluate(fields, answers).Enabled;

    /// <summary>Whether the application can supply this field's options yet.</summary>
    public static bool OptionsReady(IReadOnlyList<FormField> fields, FormField field, IReadOnlyDictionary<string, FormValue> answers)
    {
        var (enabled, effective) = Evaluate(fields, answers);
        return field.OptionsFrom is { } from && enabled.Contains(field.Id)
            && from.DependsOn.All(id => IsAnswered(effective.GetValueOrDefault(id)));
    }

    // Conditions ignore answers that are disabled or have the wrong type, and treat an untouched checkbox as unchecked.
    private static (HashSet<string> Enabled, Dictionary<string, FormValue> Effective) Evaluate(IReadOnlyList<FormField> fields,
        IReadOnlyDictionary<string, FormValue> answers)
    {
        var enabled = new HashSet<string>(StringComparer.Ordinal);
        var effective = new Dictionary<string, FormValue>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (field.Type == FormFieldTypes.Content || (field.EnabledWhen is { } condition && !IsTrue(condition, effective)))
                continue;
            enabled.Add(field.Id);
            if (answers.TryGetValue(field.Id, out var value) && HasExpectedType(field, value))
                effective[field.Id] = value;
            else if (field.Type == FormFieldTypes.Checkbox)
                effective[field.Id] = false;
        }
        return (enabled, effective);
    }

    private static bool HasExpectedType(FormField field, FormValue value) =>
        field.Type == FormFieldTypes.Checkbox ? value.Checked is not null : value.Text is not null;

    /// <summary>Sets one answer, then clears answers that depended on the old value or belong to a field that is now disabled.</summary>
    public static IReadOnlyDictionary<string, FormValue> ChangeAnswer(IReadOnlyList<FormField> fields,
        IReadOnlyDictionary<string, FormValue> answers, string fieldId, FormValue? value)
    {
        if (answers.GetValueOrDefault(fieldId) == value)
            return answers;

        var next = new Dictionary<string, FormValue>(answers, StringComparer.Ordinal);
        next.Remove(fieldId);
        if (value is not null)
            next[fieldId] = value;
        var changed = new HashSet<string>(StringComparer.Ordinal) { fieldId };
        foreach (var field in fields)
        {
            if (field.OptionsFrom?.DependsOn.Any(changed.Contains) == true)
            {
                next.Remove(field.Id);
                changed.Add(field.Id);
            }
        }
        var enabled = EnabledFields(fields, next);
        return next.Where(answer => enabled.Contains(answer.Key)).ToDictionary(StringComparer.Ordinal);
    }

    /// <summary>Checks answers. Pass the current options of every field that uses <see cref="FormField.OptionsFrom"/>.</summary>
    public static IReadOnlyList<FormError> ValidateAnswers(IReadOnlyList<FormField> fields,
        IReadOnlyDictionary<string, FormValue> answers, IReadOnlyDictionary<string, IReadOnlyList<FormOption>>? options = null)
    {
        options ??= NoOptions;
        var errors = new List<FormError>();
        var enabled = EnabledFields(fields, answers);
        foreach (var field in fields)
        {
            if (field.Type == FormFieldTypes.Content)
                continue;
            var value = answers.GetValueOrDefault(field.Id);
            if (!enabled.Contains(field.Id))
            {
                if (value is not null && value.Text != "" && value.Checked != false)
                    errors.Add(new(field.Id, "disabled", $"{field.Label} is not available yet."));
                continue;
            }
            if (value is not null && !HasExpectedType(field, value))
            {
                errors.Add(new(field.Id, "type", $"{field.Label} has an unexpected value."));
                continue;
            }
            if (IsText(field) && value?.Text!.Length > MaxLengthOf(field))
            {
                errors.Add(new(field.Id, "maxLength", $"{field.Label} must be {MaxLengthOf(field)} characters or fewer."));
                continue;
            }
            if (!IsAnswered(value))
            {
                if (field.Required)
                    errors.Add(new(field.Id, "required", field.Type == FormFieldTypes.Checkbox
                        ? $"Check \"{field.Label}\" to continue." : $"{field.Label} is required."));
                continue;
            }
            if (IsText(field) && value!.Text!.Length < (field.MinLength ?? 0))
                errors.Add(new(field.Id, "minLength", $"{field.Label} must be at least {field.MinLength} characters."));
            if (field.Type == FormFieldTypes.Select)
            {
                var available = field.Options ?? options.GetValueOrDefault(field.Id) ?? [];
                if (!available.Any(option => option.Value == value!.Text))
                    errors.Add(new(field.Id, "option", $"Choose an available option for {field.Label}."));
            }
        }
        var inputs = fields.Where(field => field.Type != FormFieldTypes.Content).Select(field => field.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in answers.Keys.Where(id => !inputs.Contains(id)).Order(StringComparer.Ordinal))
            errors.Add(new(id, "unknownField", "This form does not have that field."));
        return errors;
    }

    /// <summary>Checks that a set of fields makes a usable form.</summary>
    public static IReadOnlyList<FormError> ValidateFields(IReadOnlyList<FormField> fields)
    {
        if (fields.Count > MaximumFields)
            return [new("", "count", $"A form can have at most {MaximumFields} fields.")];

        var errors = new List<FormError>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var earlier = new Dictionary<string, FormField>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            void Add(string code, string message) => errors.Add(new(field.Id, code, message));
            var name = NameOf(field);
            if (!FieldId().IsMatch(field.Id)) Add("id", "A field ID is not valid.");
            else if (ids.Contains(field.Id)) Add("duplicate", $"The field ID {field.Id} is used more than once.");
            ids.Add(field.Id);
            if (!FormFieldTypes.All.Contains(field.Type))
            {
                Add("type", $"{name} has an unknown type.");
                continue;
            }
            var content = field.Type == FormFieldTypes.Content;
            if (content && IsBlank(field.Text)) Add("text", "Enter the text to show.");
            if (!content && IsBlank(field.Label)) Add("label", "Enter a label.");
            if (field.Label.Length > MaximumLabelLength || field.Help?.Length > MaximumLabelLength || field.Text?.Length > MaximumTextLength)
                Add("length", $"{field.Id} has text that is too long.");
            if (content && field.Required) Add("required", "Read-only text cannot be required.");
            if (!HasValidOptions(field)) Add("options", $"{name} needs at least one option, and each needs its own value and label.");
            if (!HasValidLengths(field)) Add("limits", $"{name} has character limits that are not valid.");
            if (field.EnabledWhen is { } condition && (content || !IsValid(condition, earlier, 1)))
                Add("condition", $"{name} has a condition that is not valid. It can only use fields above it.");
            if (field.OptionsFrom?.DependsOn.Any(id => !earlier.ContainsKey(id)) == true)
                Add("dependsOn", $"{name} depends on a field that is not above it.");
            if (!content) earlier[field.Id] = field;
        }
        return errors;
    }

    /// <summary>Checks an editor's fields against the stored form. Never trust the locks that a browser sends back.</summary>
    public static IReadOnlyList<FormError> ValidateEdit(FormDefinition current, IReadOnlyList<FormField> proposed)
    {
        var errors = new List<FormError>();
        for (var index = 0; index < current.Fields.Count; index++)
        {
            var field = current.Fields[index];
            var position = IndexOf(proposed, field.Id);
            var name = NameOf(field);
            if (position < 0)
            {
                if (!CanRemove(field)) errors.Add(new(field.Id, "locked", $"{name} cannot be removed."));
                continue;
            }
            if (field.Locked ? !FormJson.AreSame(field, proposed[position]) : !HasSameManagedSettings(field, proposed[position]))
                errors.Add(new(field.Id, "locked", $"{name} has settings that cannot be changed."));
            if (field.Pinned && position != index) errors.Add(new(field.Id, "pinned", $"{name} cannot be moved."));
        }
        foreach (var field in proposed.Where(field => IndexOf(current.Fields, field.Id) < 0))
        {
            if (!current.EditorFieldTypes.Contains(field.Type))
                errors.Add(new(field.Id, "notAllowed", $"{NameOf(field)} has a type that cannot be added to this form."));
            if (field.Locked || field.Pinned || field.OptionsFrom is not null)
                errors.Add(new(field.Id, "locked", $"{NameOf(field)} uses settings that only the application can set."));
        }
        return [.. errors, .. ValidateFields(proposed)];
    }

    public static bool CanRemove(FormField field) => !field.Locked && !field.Pinned;

    /// <summary>Whether an editor can swap the field at index with its neighbor; offset is -1 or 1.</summary>
    public static bool CanMove(IReadOnlyList<FormField> fields, int index, int offset)
    {
        var neighbor = index + offset;
        return index >= 0 && index < fields.Count && neighbor >= 0 && neighbor < fields.Count
            && !fields[index].Pinned && !fields[neighbor].Pinned;
    }

    private static bool IsTrue(FormCondition condition, IReadOnlyDictionary<string, FormValue> answers)
    {
        if (condition.All is { } all) return all.All(item => IsTrue(item, answers));
        if (condition.Any is { } any) return any.Any(item => IsTrue(item, answers));
        var value = answers.GetValueOrDefault(condition.Field ?? "");
        return condition.Op switch
        {
            "answered" => IsAnswered(value),
            "equals" => value == condition.Value,
            "notEquals" => IsAnswered(value) && value != condition.Value,
            _ => false
        };
    }

    private static bool IsValid(FormCondition condition, Dictionary<string, FormField> earlier, int depth)
    {
        if (depth > MaximumConditionDepth)
            return false;
        if ((condition.All ?? condition.Any) is { } group)
            return !(condition.All is not null && condition.Any is not null) && condition.Field is null && condition.Op is null
                && condition.Value is null && group.Count > 0 && group.All(item => IsValid(item, earlier, depth + 1));
        if (!earlier.TryGetValue(condition.Field ?? "", out var field))
            return false;
        if (condition.Op == "answered")
            return condition.Value is null;
        var checkbox = field.Type == FormFieldTypes.Checkbox;
        return (condition.Op == "equals" || (condition.Op == "notEquals" && !checkbox))
            && (checkbox ? condition.Value?.Checked is not null : condition.Value?.Text is not null);
    }

    private static bool HasValidOptions(FormField field)
    {
        if (field.Type != FormFieldTypes.Select) return field.Options is null && field.OptionsFrom is null;
        if (field.OptionsFrom is { } from) return field.Options is null && !IsBlank(from.Source);
        return field.Options is { Count: > 0 } options
            && options.All(option => !IsBlank(option.Value) && !IsBlank(option.Label))
            && options.DistinctBy(option => option.Value, StringComparer.Ordinal).Count() == options.Count;
    }

    private static bool HasValidLengths(FormField field)
    {
        if (!IsText(field)) return field.MinLength is null && field.MaxLength is null;
        var maximum = MaxLengthOf(field);
        return maximum is >= 1 and <= MaximumTextLength && (field.MinLength ?? 0) >= 0 && (field.MinLength ?? 0) <= maximum;
    }

    private static bool HasSameManagedSettings(FormField left, FormField right) =>
        left.Type == right.Type && !right.Locked && left.Pinned == right.Pinned
        && left.OptionsFrom?.Source == right.OptionsFrom?.Source
        && (left.OptionsFrom?.DependsOn ?? []).SequenceEqual(right.OptionsFrom?.DependsOn ?? []);

    private static int IndexOf(IReadOnlyList<FormField> fields, string id)
    {
        for (var index = 0; index < fields.Count; index++)
            if (fields[index].Id == id) return index;
        return -1;
    }

    private static bool IsText(FormField field) => field.Type is FormFieldTypes.ShortText or FormFieldTypes.LongText;
    private static string NameOf(FormField field) => IsBlank(field.Label) ? field.Id : field.Label;

    // JavaScript and .NET disagree about two characters, so this matches String.prototype.trim.
    private static bool IsBlank(string? value) =>
        value is null || value.All(character => character == '\uFEFF' || (character != '\u0085' && char.IsWhiteSpace(character)));

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FieldId();
}
