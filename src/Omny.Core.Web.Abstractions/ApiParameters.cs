using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Omny.Core.Web;

[AttributeUsage(AttributeTargets.Parameter)]
public sealed class FromRouteAttribute : Attribute
{
    public string? Name { get; set; }
}

[AttributeUsage(AttributeTargets.Parameter)]
public sealed class FromQueryAttribute : Attribute
{
    public string? Name { get; set; }
}

[AttributeUsage(AttributeTargets.Parameter)]
public sealed class FromHeaderAttribute : Attribute
{
    public string? Name { get; set; }
}

[AttributeUsage(AttributeTargets.Parameter)]
public sealed class FromFormAttribute : Attribute
{
    public string? Name { get; set; }
}

[AttributeUsage(AttributeTargets.Parameter)]
public sealed class FromBodyAttribute : Attribute
{
    public Type? JsonContext { get; set; }
}

public enum ApiParameterSource { Route, Query, Header, Form, Body }

public sealed record ApiParameter(string Name, ApiParameterSource Source, Type Type, bool Required,
    string? Description, string? ContentType = null);

public sealed record ApiOperation(string? Title, string? Description, string? OperationId,
    IReadOnlyList<ApiParameter> Parameters);

public interface IHttpEndpointMetadata : IHttpEndpoints
{
    void Map(string pattern, HttpMethod methods, bool requireAuthorization, ApiHandler handler, ApiOperation metadata);
}

public static class ApiParameters
{
    public static void Map(IHttpEndpoints endpoints, string pattern, HttpMethod methods, bool requireAuthorization,
        ApiHandler handler, ApiOperation metadata)
    {
        if (endpoints is IHttpEndpointMetadata documented)
            documented.Map(pattern, methods, requireAuthorization, handler, metadata);
        else
            endpoints.Map(pattern, methods, requireAuthorization, handler);
    }

    public static string? Read(ApiRequest request, ApiParameterSource source, string name) => source switch
    {
        ApiParameterSource.Route => request.RouteValues.GetValueOrDefault(name),
        ApiParameterSource.Query => Field(request.Query.TrimStart('?'), name),
        ApiParameterSource.Header => request.Header(name),
        ApiParameterSource.Form => request.Header("Content-Type")?.Split(';')[0].Trim()
            .Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) == true
                ? Field(request.Body, name) : null,
        ApiParameterSource.Body => request.Body.Length == 0 ? null : request.Body,
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    public static bool TryParse<T>(string value, out T result) where T : IParsable<T>
    {
        if (T.TryParse(value, CultureInfo.InvariantCulture, out var parsed))
        {
            result = parsed;
            return true;
        }
        result = default!;
        return false;
    }

    public static bool TryReadJson<T>(string value, JsonTypeInfo<T> info, out T? result)
    {
        try
        {
            result = JsonSerializer.Deserialize(value, info);
            return result is not null;
        }
        catch (JsonException)
        {
            result = default;
            return false;
        }
    }

    public static ValueTask<ApiResponse> Invalid(string name) => ValueTask.FromResult(new ApiResponse(400, $"Invalid or missing parameter: {name}"));

    private static string? Field(string encoded, string name)
    {
        string? value = null;
        foreach (var field in encoded.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = field.IndexOf('=');
            var key = separator < 0 ? field : field[..separator];
            if (!string.Equals(Decode(key), name, StringComparison.OrdinalIgnoreCase))
                continue;
            if (value is not null)
                return null;
            value = separator < 0 ? "" : Decode(field[(separator + 1)..]);
        }
        return value;
    }

    private static string Decode(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));
}
