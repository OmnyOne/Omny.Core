using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Omny.Core.Forms;

/// <summary>Calls the form routes of either backend. The client's base address must be the site root.</summary>
public sealed class FormClient(HttpClient http)
{
    public async Task<FormDefinition?> FindAsync(string formId, int? version = null, CancellationToken cancellationToken = default)
    {
        using var response = await http.GetAsync(Path(formId) + (version is null ? "" : $"/versions/{version}"), cancellationToken);
        return response.StatusCode == HttpStatusCode.NotFound
            ? null : await ReadAsync(response, FormJson.Default.FormDefinition, cancellationToken);
    }

    public async Task<IReadOnlyList<FormOption>> OptionsAsync(string formId, string fieldId,
        IReadOnlyDictionary<string, FormValue> answers, CancellationToken cancellationToken = default)
    {
        using var response = await PostAsync($"{Path(formId)}/options/{Uri.EscapeDataString(fieldId)}",
            new FormOptionsRequest { Answers = answers! }, FormJson.Default.FormOptionsRequest, cancellationToken);
        return await ReadAsync(response, FormJson.Default.FormOptionArray, cancellationToken);
    }

    public async Task<FormChange> SaveAsync(string formId, int baseVersion, IReadOnlyList<FormField> fields,
        CancellationToken cancellationToken = default)
    {
        using var response = await PostAsync(Path(formId) + "/versions", new FormEditRequest { BaseVersion = baseVersion, Fields = fields },
            FormJson.Default.FormEditRequest, cancellationToken);
        return response.StatusCode switch
        {
            HttpStatusCode.Conflict => new(FormStatus.VersionChanged),
            HttpStatusCode.UnprocessableEntity => new(FormStatus.Invalid, Errors: await ReadErrorsAsync(response, cancellationToken)),
            _ => new(FormStatus.Accepted, await ReadAsync(response, FormJson.Default.FormDefinition, cancellationToken))
        };
    }

    public async Task<FormSendResult> SubmitAsync(string formId, int version, IReadOnlyDictionary<string, FormValue> answers,
        CancellationToken cancellationToken = default)
    {
        using var response = await PostAsync(Path(formId) + "/submissions", new FormSubmitRequest { Version = version, Answers = answers! },
            FormJson.Default.FormSubmitRequest, cancellationToken);
        return response.StatusCode switch
        {
            HttpStatusCode.Conflict => new(FormStatus.VersionChanged),
            HttpStatusCode.UnprocessableEntity => new(FormStatus.Invalid, Errors: await ReadErrorsAsync(response, cancellationToken)),
            _ => new(FormStatus.Accepted, (await ReadAsync(response, FormJson.Default.FormSubmitted, cancellationToken)).Id)
        };
    }

    public async Task<IReadOnlyList<FormSubmission>> SubmissionsAsync(string formId, CancellationToken cancellationToken = default)
    {
        using var response = await http.GetAsync(Path(formId) + "/submissions", cancellationToken);
        return await ReadAsync(response, FormJson.Default.FormSubmissionArray, cancellationToken);
    }

    private static string Path(string formId) => "api/forms/" + Uri.EscapeDataString(formId);

    private async Task<HttpResponseMessage> PostAsync<T>(string path, T body, JsonTypeInfo<T> type, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, type), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Omny-CSRF", "1");
        return await http.SendAsync(request, cancellationToken);
    }

    private static async Task<IReadOnlyList<FormError>> ReadErrorsAsync(HttpResponseMessage response, CancellationToken cancellationToken) =>
        JsonSerializer.Deserialize(await response.Content.ReadAsStringAsync(cancellationToken), FormJson.Default.FormErrorArray) ?? [];

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> type, CancellationToken cancellationToken)
    {
        response.EnsureSuccessStatusCode();
        return JsonSerializer.Deserialize(await response.Content.ReadAsStringAsync(cancellationToken), type)
            ?? throw new JsonException("The response was empty.");
    }
}

public sealed record FormSendResult(FormStatus Status, string? SubmissionId = null, IReadOnlyList<FormError>? Errors = null);
