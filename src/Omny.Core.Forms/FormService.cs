namespace Omny.Core.Forms;

/// <summary>
/// Persistence supplied by the application. Versions are immutable. <see cref="AddVersionAsync"/> must be atomic: it
/// returns false when that version already exists, which is what stops two editors from overwriting each other.
/// </summary>
public interface IFormStore
{
    ValueTask<FormDefinition?> FindAsync(string tenantId, string formId, int? version, CancellationToken cancellationToken);
    ValueTask<IReadOnlyList<int>> VersionsAsync(string tenantId, string formId, CancellationToken cancellationToken);
    ValueTask<bool> AddVersionAsync(string tenantId, FormDefinition form, CancellationToken cancellationToken);
    ValueTask AddSubmissionAsync(string tenantId, FormSubmission submission, CancellationToken cancellationToken);
    ValueTask<IReadOnlyList<FormSubmission>> SubmissionsAsync(string tenantId, string formId, CancellationToken cancellationToken);
}

/// <summary>Keeps forms in memory, for tests and samples.</summary>
public sealed class MemoryFormStore : IFormStore
{
    private readonly Lock gate = new();
    private readonly Dictionary<(string, string), List<FormDefinition>> forms = [];
    private readonly Dictionary<(string, string), List<FormSubmission>> received = [];

    public ValueTask<FormDefinition?> FindAsync(string tenantId, string formId, int? version, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var versions = forms.GetValueOrDefault((tenantId, formId));
            return ValueTask.FromResult(version is { } number
                ? versions?.ElementAtOrDefault(number - 1) : versions?.LastOrDefault());
        }
    }

    public ValueTask<IReadOnlyList<int>> VersionsAsync(string tenantId, string formId, CancellationToken cancellationToken)
    {
        lock (gate)
            return ValueTask.FromResult<IReadOnlyList<int>>(
                [.. forms.GetValueOrDefault((tenantId, formId), []).Select(form => form.Version)]);
    }

    public ValueTask<bool> AddVersionAsync(string tenantId, FormDefinition form, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var versions = forms.GetValueOrDefault((tenantId, form.Id), []);
            if (form.Version != versions.Count + 1)
                return ValueTask.FromResult(false);
            versions.Add(form);
            forms[(tenantId, form.Id)] = versions;
            return ValueTask.FromResult(true);
        }
    }

    public ValueTask AddSubmissionAsync(string tenantId, FormSubmission submission, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var key = (tenantId, submission.FormId);
            if (!received.TryGetValue(key, out var submissions))
                received[key] = submissions = [];
            submissions.Add(submission);
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<FormSubmission>> SubmissionsAsync(string tenantId, string formId, CancellationToken cancellationToken)
    {
        lock (gate)
            return ValueTask.FromResult<IReadOnlyList<FormSubmission>>([.. received.GetValueOrDefault((tenantId, formId), [])]);
    }
}

public sealed record FormOptionQuery(string TenantId, string FormId, string FieldId, IReadOnlyDictionary<string, FormValue> Answers);
public delegate ValueTask<IReadOnlyList<FormOption>> FormOptionSource(FormOptionQuery query, CancellationToken cancellationToken);

public sealed record NewForm(string Id, string Title, IReadOnlyList<FormField> Fields, params string[] EditorFieldTypes);

public enum FormStatus { Accepted, Invalid, VersionChanged, NotFound }

public sealed record FormChange(FormStatus Status, FormDefinition? Form = null, IReadOnlyList<FormError>? Errors = null);
public sealed record FormSubmitResult(FormStatus Status, FormSubmission? Submission = null, IReadOnlyList<FormError>? Errors = null);

/// <summary>Versions forms, resolves application options and validates submissions. Callers authorize access first.</summary>
public sealed class FormService(IFormStore store, IReadOnlyDictionary<string, FormOptionSource>? sources = null)
{
    private readonly IReadOnlyDictionary<string, FormOptionSource> sources = sources ?? new Dictionary<string, FormOptionSource>();

    public ValueTask<FormDefinition?> FindAsync(string tenantId, string formId, int? version = null,
        CancellationToken cancellationToken = default) => store.FindAsync(tenantId, formId, version, cancellationToken);

    public ValueTask<IReadOnlyList<int>> VersionsAsync(string tenantId, string formId, CancellationToken cancellationToken = default) =>
        store.VersionsAsync(tenantId, formId, cancellationToken);

    public ValueTask<IReadOnlyList<FormSubmission>> SubmissionsAsync(string tenantId, string formId,
        CancellationToken cancellationToken = default) => store.SubmissionsAsync(tenantId, formId, cancellationToken);

    /// <summary>Creates version 1. The application decides which fields are locked or pinned.</summary>
    public ValueTask<FormChange> CreateAsync(string tenantId, NewForm form, CancellationToken cancellationToken = default)
    {
        var errors = new List<FormError>();
        if (form.EditorFieldTypes.Any(type => !FormFieldTypes.All.Contains(type)))
            errors.Add(new("", "form", "The form allows an unknown field type."));
        if (string.IsNullOrWhiteSpace(form.Id) || string.IsNullOrWhiteSpace(form.Title))
            errors.Add(new("", "form", "A form needs an ID and a title."));
        errors.AddRange(Validate(form.Fields));
        return SaveAsync(tenantId, new FormDefinition
        {
            Id = form.Id, Version = 1, Title = form.Title, EditorFieldTypes = form.EditorFieldTypes, Fields = form.Fields
        }, errors, cancellationToken);
    }

    /// <summary>Saves an editor's fields as the next version, after enforcing what the application locked.</summary>
    public ValueTask<FormChange> EditAsync(string tenantId, string formId, int baseVersion, IReadOnlyList<FormField> fields,
        CancellationToken cancellationToken = default) =>
        ReviseAsync(tenantId, formId, baseVersion, fields, current => FormRules.ValidateEdit(current, fields), cancellationToken);

    /// <summary>Saves the application's own change as the next version. This can change locked fields.</summary>
    public ValueTask<FormChange> PublishAsync(string tenantId, string formId, int baseVersion, IReadOnlyList<FormField> fields,
        CancellationToken cancellationToken = default) =>
        ReviseAsync(tenantId, formId, baseVersion, fields, _ => Validate(fields), cancellationToken);

    /// <summary>Returns null when the form has no such field. Returns no options until the fields it depends on are answered.</summary>
    public async ValueTask<IReadOnlyList<FormOption>?> OptionsAsync(string tenantId, string formId, string fieldId,
        IReadOnlyDictionary<string, FormValue?> answers, CancellationToken cancellationToken = default)
    {
        var form = await store.FindAsync(tenantId, formId, null, cancellationToken);
        var field = form?.Fields.FirstOrDefault(item => item.Id == fieldId && item.OptionsFrom is not null);
        return field is null ? null : await ResolveAsync(tenantId, form!, field, Given(answers), cancellationToken);
    }

    public async ValueTask<FormSubmitResult> SubmitAsync(string tenantId, string formId, int version,
        IReadOnlyDictionary<string, FormValue?> answers, CancellationToken cancellationToken = default)
    {
        var form = await store.FindAsync(tenantId, formId, null, cancellationToken);
        if (form is null) return new(FormStatus.NotFound);
        if (form.Version != version) return new(FormStatus.VersionChanged);

        var given = Given(answers);
        var options = new Dictionary<string, IReadOnlyList<FormOption>>(StringComparer.Ordinal);
        foreach (var field in form.Fields)
            if (field.OptionsFrom is not null && FormRules.IsAnswered(given.GetValueOrDefault(field.Id)))
                options[field.Id] = await ResolveAsync(tenantId, form, field, given, cancellationToken);
        var errors = FormRules.ValidateAnswers(form.Fields, given, options);
        if (errors.Count > 0) return new(FormStatus.Invalid, Errors: errors);

        var enabled = FormRules.EnabledFields(form.Fields, given);
        var submission = new FormSubmission(Guid.NewGuid().ToString(), formId, version, DateTimeOffset.UtcNow,
            given.Where(answer => enabled.Contains(answer.Key) && answer.Value.Text != "").ToDictionary(StringComparer.Ordinal));
        await store.AddSubmissionAsync(tenantId, submission, cancellationToken);
        return new(FormStatus.Accepted, submission);
    }

    private async ValueTask<IReadOnlyList<FormOption>> ResolveAsync(string tenantId, FormDefinition form, FormField field,
        IReadOnlyDictionary<string, FormValue> answers, CancellationToken cancellationToken)
    {
        if (!FormRules.OptionsReady(form.Fields, field, answers))
            return [];
        var from = field.OptionsFrom!;
        if (!sources.TryGetValue(from.Source, out var source))
            throw new InvalidOperationException($"No option source is registered as {from.Source}.");
        var needed = from.DependsOn.Distinct().ToDictionary(id => id, id => answers[id], StringComparer.Ordinal);
        return await source(new(tenantId, form.Id, field.Id, needed), cancellationToken);
    }

    private async ValueTask<FormChange> ReviseAsync(string tenantId, string formId, int baseVersion, IReadOnlyList<FormField> fields,
        Func<FormDefinition, IReadOnlyList<FormError>> check, CancellationToken cancellationToken)
    {
        var current = await store.FindAsync(tenantId, formId, null, cancellationToken);
        if (current is null) return new(FormStatus.NotFound);
        if (current.Version != baseVersion) return new(FormStatus.VersionChanged);
        return await SaveAsync(tenantId, current with { Version = baseVersion + 1, Fields = fields }, check(current), cancellationToken);
    }

    private IReadOnlyList<FormError> Validate(IReadOnlyList<FormField> fields) =>
        [.. FormRules.ValidateFields(fields), .. fields
            .Where(field => field.OptionsFrom is { } from && !sources.ContainsKey(from.Source))
            .Select(field => new FormError(field.Id, "source", $"No option source is registered as {field.OptionsFrom!.Source}."))];

    private async ValueTask<FormChange> SaveAsync(string tenantId, FormDefinition form, IReadOnlyList<FormError> errors,
        CancellationToken cancellationToken)
    {
        if (errors.Count > 0) return new(FormStatus.Invalid, Errors: errors);
        return await store.AddVersionAsync(tenantId, form, cancellationToken)
            ? new(FormStatus.Accepted, form) : new(FormStatus.VersionChanged);
    }

    private static Dictionary<string, FormValue> Given(IReadOnlyDictionary<string, FormValue?> answers) =>
        answers.Where(answer => answer.Value is not null).ToDictionary(answer => answer.Key, answer => answer.Value!, StringComparer.Ordinal);
}
