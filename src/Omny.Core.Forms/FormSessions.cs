using System.Security.Cryptography;
using System.Text.Json;

namespace Omny.Core.Forms;

public enum FormSessionStatus { Loading, Missing, Ready, Sending, Sent }

/// <summary>The state behind a form that someone is filling in. UI components only render it.</summary>
public sealed class FormSession(FormClient client, string formId, Action? changed = null)
{
    internal const string Unavailable = "The form could not be reached. Try again.";

    private sealed class LoadedOptions(string key)
    {
        public string Key { get; } = key;
        public IReadOnlyList<FormOption>? Items { get; set; }
    }

    private readonly Dictionary<string, LoadedOptions> options = [];
    private bool attempted;

    public FormDefinition? Form { get; private set; }
    public IReadOnlyDictionary<string, FormValue> Answers { get; private set; } = new Dictionary<string, FormValue>();
    public IReadOnlyList<FormError> Errors { get; private set; } = [];
    public FormSessionStatus Status { get; private set; }
    public string Message { get; private set; } = "";

    public async Task LoadAsync()
    {
        try
        {
            Form = await client.FindAsync(formId);
            Status = Form is null ? FormSessionStatus.Missing : FormSessionStatus.Ready;
            Message = "";
        }
        catch (Exception error) when (IsTransport(error))
        {
            Message = Unavailable;
        }
        changed?.Invoke();
        await LoadOptionsAsync();
    }

    public bool IsEnabled(FormField field) =>
        Form is not null && Status != FormSessionStatus.Sending && FormRules.EnabledFields(Form.Fields, Answers).Contains(field.Id)
        && (field.OptionsFrom is null || OptionsFor(field).Count > 0);

    public bool IsLoading(FormField field) => options.TryGetValue(field.Id, out var entry) && entry.Items is null;

    public IReadOnlyList<FormOption> OptionsFor(FormField field) => field.Options ?? options.GetValueOrDefault(field.Id)?.Items ?? [];

    public string? ErrorFor(FormField field) => Errors.FirstOrDefault(error => error.FieldId == field.Id)?.Message;

    public async Task SetAnswerAsync(string fieldId, FormValue? value)
    {
        if (Form is null || Status != FormSessionStatus.Ready) return;
        Answers = FormRules.ChangeAnswer(Form.Fields, Answers, fieldId, value);
        if (attempted) Validate();
        changed?.Invoke();
        await LoadOptionsAsync();
    }

    /// <summary>Returns the submission ID, or null when the answers were not accepted.</summary>
    public async Task<string?> SubmitAsync()
    {
        if (Form is null || Status != FormSessionStatus.Ready) return null;
        attempted = true;
        Message = "";
        if (!Validate())
        {
            changed?.Invoke();
            return null;
        }
        Status = FormSessionStatus.Sending;
        changed?.Invoke();
        try
        {
            var result = await client.SubmitAsync(formId, Form.Version, Answers);
            if (result.Status == FormStatus.Accepted)
            {
                Status = FormSessionStatus.Sent;
                changed?.Invoke();
                return result.SubmissionId;
            }
            Status = FormSessionStatus.Ready;
            if (result.Status == FormStatus.Invalid)
            {
                Errors = result.Errors ?? [];
                Message = "Check the highlighted answers.";
            }
            else
            {
                await RefreshAsync();
            }
            // Options may have run out since they were loaded.
            options.Clear();
            changed?.Invoke();
            await LoadOptionsAsync();
        }
        catch (Exception error) when (IsTransport(error))
        {
            Status = FormSessionStatus.Ready;
            Message = Unavailable;
            changed?.Invoke();
        }
        return null;
    }

    /// <summary>Moves to the newest version and keeps the answers that still apply.</summary>
    private async Task RefreshAsync()
    {
        var previous = Form!;
        Form = await client.FindAsync(formId);
        if (Form is null)
        {
            Status = FormSessionStatus.Missing;
            return;
        }
        var answers = Answers;
        Answers = new Dictionary<string, FormValue>();
        foreach (var field in Form.Fields.Where(field => previous.Fields.Any(item => item.Id == field.Id && item.Type == field.Type)))
            Answers = FormRules.ChangeAnswer(Form.Fields, Answers, field.Id, answers.GetValueOrDefault(field.Id));
        Errors = [];
        attempted = false;
        Message = "This form has been updated. Check your answers, then submit again.";
    }

    private bool Validate()
    {
        Errors = FormRules.ValidateAnswers(Form!.Fields, Answers, Form.Fields.ToDictionary(field => field.Id, OptionsFor));
        return Errors.Count == 0;
    }

    private Task LoadOptionsAsync() => Form is not { } form ? Task.CompletedTask
        : Task.WhenAll(form.Fields.Where(field => field.OptionsFrom is not null).Select(field => LoadOptionsAsync(form, field)));

    private async Task LoadOptionsAsync(FormDefinition form, FormField field)
    {
        if (!FormRules.OptionsReady(form.Fields, field, Answers))
        {
            options.Remove(field.Id);
            return;
        }
        var needed = field.OptionsFrom!.DependsOn.Distinct().ToDictionary(id => id, id => Answers[id]);
        var entry = new LoadedOptions(JsonSerializer.Serialize(new FormOptionsRequest { Answers = needed! }, FormJson.Default.FormOptionsRequest));
        if (options.GetValueOrDefault(field.Id)?.Key == entry.Key) return;
        options[field.Id] = entry;
        changed?.Invoke();
        try
        {
            var items = await client.OptionsAsync(form.Id, field.Id, needed);
            // A newer answer may have replaced this request.
            if (options.GetValueOrDefault(field.Id) != entry) return;
            entry.Items = items;
        }
        catch (Exception error) when (IsTransport(error))
        {
            if (options.GetValueOrDefault(field.Id) != entry) return;
            options.Remove(field.Id);
            Message = Unavailable;
        }
        var withdrawn = entry.Items is { } available && Answers.GetValueOrDefault(field.Id) is { } answer
            && !available.Any(option => option.Value == answer.Text);
        if (withdrawn) Answers = FormRules.ChangeAnswer(form.Fields, Answers, field.Id, null);
        changed?.Invoke();
        if (withdrawn) await LoadOptionsAsync();
    }

    internal static bool IsTransport(Exception error) => error is HttpRequestException or JsonException or TaskCanceledException;
}

/// <summary>The state behind the form editor. The server repeats every check made here.</summary>
public sealed class FormEditorSession(FormClient client, string formId, Action? changed = null)
{
    public FormDefinition? Form { get; private set; }
    public IReadOnlyList<FormField> Fields { get; private set; } = [];
    public IReadOnlyList<FormError> Errors { get; private set; } = [];
    public FormSessionStatus Status { get; private set; }
    public string Message { get; private set; } = "";

    public async Task LoadAsync()
    {
        try
        {
            Open(await client.FindAsync(formId));
            Message = "";
        }
        catch (Exception error) when (FormSession.IsTransport(error))
        {
            Message = FormSession.Unavailable;
        }
        changed?.Invoke();
    }

    public string? ErrorFor(FormField field) => Errors.FirstOrDefault(error => error.FieldId == field.Id)?.Message;

    public bool CanMove(int index, int offset) => FormRules.CanMove(Fields, index, offset);

    public void Add(string type)
    {
        if (Form?.EditorFieldTypes.Contains(type) != true) return;
        Set([.. Fields, new FormField
        {
            Id = "field_" + RandomNumberGenerator.GetHexString(16, lowercase: true), Type = type,
            Text = type == FormFieldTypes.Content ? "" : null,
            Options = type == FormFieldTypes.Select ? [] : null
        }]);
    }

    public void Update(string fieldId, Func<FormField, FormField> change) =>
        Set([.. Fields.Select(field => field.Id == fieldId && !field.Locked ? change(field) : field)]);

    public void Remove(string fieldId) =>
        Set([.. Fields.Where(field => field.Id != fieldId || !FormRules.CanRemove(field))]);

    public void Move(string fieldId, int offset)
    {
        var next = Fields.ToList();
        var index = next.FindIndex(field => field.Id == fieldId);
        if (!CanMove(index, offset)) return;
        (next[index], next[index + offset]) = (next[index + offset], next[index]);
        Set(next);
    }

    public async Task<bool> SaveAsync()
    {
        if (Form is null || Status != FormSessionStatus.Ready) return false;
        Message = "";
        Errors = FormRules.ValidateEdit(Form, Fields);
        if (Errors.Count > 0)
        {
            Message = "Fix the highlighted fields, then save again.";
            changed?.Invoke();
            return false;
        }
        Status = FormSessionStatus.Sending;
        changed?.Invoke();
        var saved = false;
        try
        {
            var result = await client.SaveAsync(formId, Form.Version, Fields);
            Status = FormSessionStatus.Ready;
            switch (result.Status)
            {
                case FormStatus.Accepted:
                    Open(result.Form);
                    Message = $"Saved as version {Form.Version}.";
                    saved = true;
                    break;
                case FormStatus.Invalid:
                    Errors = result.Errors ?? [];
                    Message = "Fix the highlighted fields, then save again.";
                    break;
                default:
                    Message = "Someone else saved a newer version. Reload to see it; your changes here are not saved.";
                    break;
            }
        }
        catch (Exception error) when (FormSession.IsTransport(error))
        {
            Status = FormSessionStatus.Ready;
            Message = FormSession.Unavailable;
        }
        changed?.Invoke();
        return saved;
    }

    /// <summary>Reads one option per line. An option whose label is unchanged keeps its value.</summary>
    public static IReadOnlyList<FormOption> ReadOptionLines(string? text, IReadOnlyList<FormOption>? current) =>
        [.. (text ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(label => current?.FirstOrDefault(option => option.Label == label) ?? new FormOption(label, label))];

    private void Open(FormDefinition? form)
    {
        Form = form;
        Fields = form?.Fields ?? [];
        Errors = [];
        Status = form is null ? FormSessionStatus.Missing : FormSessionStatus.Ready;
    }

    private void Set(IReadOnlyList<FormField> fields)
    {
        if (Status != FormSessionStatus.Ready) return;
        Fields = fields;
        Message = "";
        changed?.Invoke();
    }
}
