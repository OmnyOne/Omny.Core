using System.Linq.Expressions;
using System.Reflection;
using Omny.Core.Web;

namespace Omny.Core;

/// <summary>
/// Discovers API methods marked with <see cref="WebApiAttribute"/> and passes
/// their delegates to an <see cref="IApiMapper"/> implementation.
/// </summary>
public static class ApiMapperExtensions
{
    /// <summary>
    /// Maps every method on <paramref name="api"/> decorated with
    /// <see cref="WebApiAttribute"/>.
    /// </summary>
    public static void Map(this IApiMapper mapper, object api)
    {
        ArgumentNullException.ThrowIfNull(mapper);
        ArgumentNullException.ThrowIfNull(api);

        var apiType = api as Type ?? api.GetType();
        var target = api is Type ? null : api;
        var methods = apiType.GetMethods(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static
        );

        foreach (var method in methods)
        {
            if (!method.IsDefined(typeof(WebApiAttribute), inherit: true))
            {
                continue;
            }

            if (method.IsAbstract || method.ContainsGenericParameters)
            {
                throw new InvalidOperationException(
                    $"Attributed API method '{method.DeclaringType?.FullName}.{method.Name}' must be concrete and non-generic."
                );
            }

            if (!method.IsStatic && target is null)
            {
                throw new InvalidOperationException(
                    $"An API instance is required to map '{method.DeclaringType?.FullName}.{method.Name}'."
                );
            }

            mapper.Map(CreateHandler(method, target));
        }
    }

    private static Delegate CreateHandler(MethodInfo method, object? target)
    {
        var delegateSignature = method.GetParameters()
            .Select(parameter => parameter.ParameterType)
            .Append(method.ReturnType);

        var delegateType = Expression.GetDelegateType(delegateSignature.ToArray());
        return target is null
            ? method.CreateDelegate(delegateType)
            : method.CreateDelegate(delegateType, target);
    }
}
