using System;

namespace D2L.Core.Web.Abstractions;


[Flags]
public enum HttpMethod
{
    Get,
    Post,
    Put,
    Delete,
    Patch
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public class WebApiAttribute(
    HttpMethod Method = HttpMethod.Get,
    string Route = "",
    bool RequireAuthorization = true
) : Attribute
{

}
