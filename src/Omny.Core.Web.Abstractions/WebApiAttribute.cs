using System;

namespace Omny.Core.Web;


[Flags]
public enum HttpMethod
{
    Get = 1 << 0,
    Post = 1 << 1,
    Put = 1 << 2,
    Delete = 1 << 3,
    Patch = 1 << 4
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public class WebApiAttribute : Attribute
{
    public HttpMethod Method { get; }

    public string Route { get; }

    public bool RequireAuthorization { get; }
    public string? Title { get; set; }
    public string? Description { get; set; }
    public string? OperationId { get; set; }

    public WebApiAttribute(
        HttpMethod Method = HttpMethod.Get,
        string Route = "",
        bool RequireAuthorization = true
    )
    {
        this.Method = Method;
        this.Route = Route;
        this.RequireAuthorization = RequireAuthorization;
    }
}
