using System.Net.Http;

namespace Omny.Core.Routing;

/// <summary>A request and the decoded values captured by its route template.</summary>
public sealed record RouteContext(
    HttpRequestMessage Request,
    IReadOnlyDictionary<string, string> RouteValues,
    CancellationToken CancellationToken);
