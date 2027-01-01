using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Omny.Core.Tenancy;
using Omny.Core.Web;
using HttpMethod = Omny.Core.Web.HttpMethod;

namespace Omny.Core.Forms.Web;

/// <summary>Decides whether the caller can edit forms or read submissions for the tenant.</summary>
public delegate ValueTask<bool> FormAuthorization(ApiRequest request, Tenant tenant, string permission, CancellationToken cancellationToken);

/// <summary>Maps the routes that createFormsHandler in @omny/forms/server serves, on any supported host.</summary>
public static class FormEndpoints
{
    public const string EditPermission = "forms.edit";
    public const string ReviewPermission = "forms.review";

    /// <summary>
    /// Maps the form routes. Reading and submitting a form is public. Other routes require a signed-in caller that
    /// <paramref name="authorize"/> accepts.
    /// </summary>
    public static void Map(IHttpEndpoints endpoints, ITenantDirectory tenants, FormService forms, FormAuthorization authorize)
    {
        void Route(string pattern, HttpMethod method, string? permission, Func<ApiRequest, string, string, CancellationToken, ValueTask<ApiResponse>> handle) =>
            endpoints.Map("/api/forms/{formId}" + pattern, method, permission is not null, async (request, token) =>
            {
                var tenant = await tenants.FindAsync(request.Host, token);
                if (tenant is null) return Empty(404);
                if (permission is not null && !await authorize(request, tenant, permission, token)) return Empty(403);
                try
                {
                    return await handle(request, tenant.Id, request.RouteValues["formId"], token);
                }
                catch (JsonException)
                {
                    return Empty(400);
                }
            });

        Route("", HttpMethod.Get, null, async (_, tenant, form, token) => Found(await forms.FindAsync(tenant, form, null, token)));

        Route("/versions", HttpMethod.Get, ReviewPermission, async (_, tenant, form, token) =>
            await forms.VersionsAsync(tenant, form, token) is { Count: > 0 } versions
                ? Json(versions.ToArray(), FormJson.Default.Int32Array) : Empty(404));

        Route("/versions/{version}", HttpMethod.Get, ReviewPermission, async (request, tenant, form, token) =>
            int.TryParse(request.RouteValues["version"], NumberStyles.None, CultureInfo.InvariantCulture, out var version) && version > 0
                ? Found(await forms.FindAsync(tenant, form, version, token)) : Empty(404));

        Route("/versions", HttpMethod.Post, EditPermission, async (request, tenant, form, token) =>
        {
            var input = FormJson.ReadEdit(request.Body);
            var result = await forms.EditAsync(tenant, form, input.BaseVersion, input.Fields, token);
            return result.Status == FormStatus.Accepted
                ? Json(result.Form!, FormJson.Default.FormDefinition, 201) : Rejected(result.Status, result.Errors);
        });

        Route("/options/{fieldId}", HttpMethod.Post, null, async (request, tenant, form, token) =>
        {
            var input = Read(request, FormJson.Default.FormOptionsRequest);
            var options = await forms.OptionsAsync(tenant, form, request.RouteValues["fieldId"], input.Answers, token);
            return options is null ? Empty(404) : Json(options.ToArray(), FormJson.Default.FormOptionArray);
        });

        Route("/submissions", HttpMethod.Post, null, async (request, tenant, form, token) =>
        {
            var input = Read(request, FormJson.Default.FormSubmitRequest);
            var result = await forms.SubmitAsync(tenant, form, input.Version, input.Answers, token);
            return result.Status == FormStatus.Accepted
                ? Json(new FormSubmitted(result.Submission!.Id), FormJson.Default.FormSubmitted, 201)
                : Rejected(result.Status, result.Errors);
        });

        Route("/submissions", HttpMethod.Get, ReviewPermission, async (_, tenant, form, token) =>
            Json((await forms.SubmissionsAsync(tenant, form, token)).ToArray(), FormJson.Default.FormSubmissionArray));
    }

    /// <summary>Authorizes with the tenant's roles, using <see cref="EditPermission"/> and <see cref="ReviewPermission"/>.</summary>
    public static FormAuthorization TenantPermissions(TenantDirectory tenants, TenantAccess access) =>
        async (request, tenant, permission, token) =>
            request.Identity is { } identity && identity.Tenant.Id == tenant.Id
            && await tenants.ResolveAsync(request.Host, token) is { } registration && registration.Tenant.Id == tenant.Id
            && await access.AllowsAsync(registration, identity.Subject, permission, token);

    private static T Read<T>(ApiRequest request, JsonTypeInfo<T> type) where T : class =>
        JsonSerializer.Deserialize(request.Body, type) ?? throw new JsonException("Expected an object.");

    private static ApiResponse Found(FormDefinition? form) =>
        form is null ? Empty(404) : Json(form, FormJson.Default.FormDefinition);

    private static ApiResponse Rejected(FormStatus status, IReadOnlyList<FormError>? errors) => status switch
    {
        FormStatus.Invalid => Json((errors ?? []).ToArray(), FormJson.Default.FormErrorArray, 422),
        FormStatus.VersionChanged => Empty(409),
        _ => Empty(404)
    };

    private static ApiResponse Json<T>(T value, JsonTypeInfo<T> type, int status = 200) =>
        ApiResponse.Json(JsonSerializer.Serialize(value, type), status) with { CacheControl = "no-store" };

    private static ApiResponse Empty(int status) => new(status, "") { CacheControl = "no-store" };
}
