using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;

namespace Omny.Core.Routing;

internal static class DelegateHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static Func<RouteContext, ValueTask<HttpResponseMessage>> Create(Delegate handler)
    {
        var parameters = handler.Method.GetParameters();
        return async context =>
        {
            var arguments = new object?[parameters.Length];
            var query = ParseQuery(context.Request.RequestUri!);
            try
            {
                for (var i = 0; i < parameters.Length; i++)
                {
                    var parameter = parameters[i];
                    var type = parameter.ParameterType;
                    if (type == typeof(RouteContext)) arguments[i] = context;
                    else if (type == typeof(HttpRequestMessage)) arguments[i] = context.Request;
                    else if (type == typeof(CancellationToken)) arguments[i] = context.CancellationToken;
                    else if (context.RouteValues.TryGetValue(parameter.Name!, out var value)
                        || query.TryGetValue(parameter.Name!, out value))
                        arguments[i] = ConvertScalar(value, type);
                    else if (parameter.HasDefaultValue) arguments[i] = parameter.DefaultValue;
                    else if (Nullable.GetUnderlyingType(type) is not null) arguments[i] = null;
                    else throw new FormatException($"Missing parameter '{parameter.Name}'.");
                }
            }
            catch (Exception e) when (e is FormatException or OverflowException or ArgumentException)
            {
                return JsonResponse(new { error = e.Message }, HttpStatusCode.BadRequest);
            }
            object? result;
            try { result = handler.DynamicInvoke(arguments); }
            catch (TargetInvocationException e) when (e.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(e.InnerException).Throw(); throw;
            }
            if (result is ValueTask valueTask) { await valueTask; result = null; }
            else
            {
                if (result is not null && result.GetType().IsGenericType
                    && result.GetType().GetGenericTypeDefinition() == typeof(ValueTask<>))
                    result = result.GetType().GetMethod("AsTask")!.Invoke(result, null);
                if (result is Task task)
                {
                    await task;
                    var returnType = handler.Method.ReturnType;
                    var hasResult = returnType.IsGenericType && (returnType.GetGenericTypeDefinition() == typeof(Task<>)
                        || returnType.GetGenericTypeDefinition() == typeof(ValueTask<>));
                    result = hasResult ? task.GetType().GetProperty("Result")?.GetValue(task) : null;
                }
            }
            return result switch
            {
                HttpResponseMessage response => response,
                null => new(HttpStatusCode.NoContent),
                string text => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "text/plain") },
                _ => JsonResponse(result)
            };
        };
    }

    private static object ConvertScalar(string value, Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(string)) return value;
        if (type == typeof(Guid)) return Guid.Parse(value);
        if (type.IsEnum) return Enum.Parse(type, value, ignoreCase: true);
        return Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
    }

    private static Dictionary<string, string> ParseQuery(Uri uri)
    {
        var query = uri.IsAbsoluteUri ? uri.Query : uri.OriginalString.Split('?', 2).ElementAtOrDefault(1) ?? "";
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = item.Split('=', 2);
            values.TryAdd(Uri.UnescapeDataString(pair[0].Replace('+', ' ')),
                pair.Length == 2 ? Uri.UnescapeDataString(pair[1].Replace('+', ' ')) : "");
        }
        return values;
    }

    private static HttpResponseMessage JsonResponse(object value, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(value, JsonOptions), Encoding.UTF8, "application/json")
    };
}
