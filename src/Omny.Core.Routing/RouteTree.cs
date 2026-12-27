using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http;
using Omny.Core.Web;
using ApiMethod = Omny.Core.Web.HttpMethod;

namespace Omny.Core.Routing;

/// <summary>A standalone, segment-based HTTP routing tree with ASP.NET-style templates.</summary>
/// <remarks>Register routes before serving requests. Matching is safe for concurrent requests.</remarks>
public sealed class RouteTree : IApiMapper
{
    private sealed class Node
    {
        public List<(RouteSegment Segment, Node Child)> Children { get; } = [];
        public Dictionary<string, Endpoint> Endpoints { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
    private sealed record Endpoint(RouteTemplate Template,
        Func<RouteContext, ValueTask<HttpResponseMessage>> Handler, bool RequireAuthorization);
    private readonly Node root = new();

    /// <summary>Required for attributed routes with RequireAuthorization=true; otherwise they return 401.</summary>
    public Func<RouteContext, ValueTask<bool>>? AuthorizeAsync { get; set; }

    public void MapGet(string template, Delegate handler) => MapMethods(template, ["GET"], handler);
    public void MapPost(string template, Delegate handler) => MapMethods(template, ["POST"], handler);
    public void MapMethods(string template, IEnumerable<string> methods, Delegate handler, bool requireAuthorization = false)
    {
        ArgumentNullException.ThrowIfNull(handler);
        MapHandler(template, methods, DelegateHandler.Create(handler), requireAuthorization);
    }

    public void MapHandler(string template, IEnumerable<string> methods,
        Func<RouteContext, ValueTask<HttpResponseMessage>> handler, bool requireAuthorization = false)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(methods);
        var parsed = new RouteTemplate(template);
        var verbs = methods.Select(m => new System.Net.Http.HttpMethod(m).Method.ToUpperInvariant()).Distinct().ToArray();
        if (verbs.Length == 0) throw new ArgumentException("At least one HTTP method is required.");
        var endpoint = new Endpoint(parsed, handler, requireAuthorization);
        // Expand only trailing omissions, sharing the same trie nodes for equivalent patterns.
        var firstOmission = Array.FindIndex(parsed.Segments, s => s.CanOmit);
        var lengths = firstOmission < 0 ? new[] { parsed.Segments.Length }
            : Enumerable.Range(firstOmission, parsed.Segments.Length - firstOmission + 1).ToArray();
        var nodes = new List<Node>();
        foreach (var length in lengths)
        {
            var node = root;
            foreach (var segment in parsed.Segments.Take(length))
            {
                var edge = node.Children.Find(e => e.Segment.Key == segment.Key);
                if (edge.Child is null)
                {
                    edge = (segment, new Node()); node.Children.Add(edge);
                    node.Children.Sort((a, b) => a.Segment.Precedence.CompareTo(b.Segment.Precedence));
                }
                node = edge.Child;
            }
            if (verbs.Any(node.Endpoints.ContainsKey))
                throw new InvalidOperationException($"An equivalent route is already registered for '{template}'.");
            nodes.Add(node);
        }
        foreach (var node in nodes)
            foreach (var verb in verbs) node.Endpoints.Add(verb, endpoint);
    }

    [RequiresUnreferencedCode("Legacy handler binding inspects endpoint metadata at runtime.")]
    [RequiresDynamicCode("Legacy handler binding may use runtime JSON serialization.")]
    public void Map(Delegate handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        foreach (WebApiAttribute attribute in handler.Method.GetCustomAttributes(typeof(WebApiAttribute), true))
        {
            const ApiMethod supported = ApiMethod.Get | ApiMethod.Post | ApiMethod.Put | ApiMethod.Delete | ApiMethod.Patch;
            if (attribute.Method == 0 || (attribute.Method & ~supported) != 0)
                throw new ArgumentOutOfRangeException(nameof(attribute.Method));
            MapMethods(attribute.Route, Enum.GetValues<ApiMethod>().Where(m => attribute.Method.HasFlag(m))
                .Select(m => m.ToString().ToUpperInvariant()), handler, attribute.RequireAuthorization);
        }
    }

    public async ValueTask<HttpResponseMessage> HandleAsync(HttpRequestMessage request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var uri = request.RequestUri ?? throw new ArgumentException("The request must have a URI.");
        var path = uri.IsAbsoluteUri ? uri.AbsolutePath : uri.OriginalString.Split('?', '#')[0];
        var trimmed = path.Trim('/');
        var parts = trimmed.Length == 0 ? [] : trimmed.Split('/');
        // Decode after splitting so an encoded slash remains part of its segment.
        parts = parts.Select(Uri.UnescapeDataString).ToArray();
        var captures = new List<string[]>();
        var method = request.Method.Method.ToUpperInvariant();
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var match = Find(root, parts, 0, captures, method, allowed);
        if (match is null && allowed.Count == 0) return new(HttpStatusCode.NotFound);
        if (match is null)
        {
            var response = new HttpResponseMessage(HttpStatusCode.MethodNotAllowed) { Content = new ByteArrayContent([]) };
            if (allowed.Contains("GET") && !allowed.Contains("HEAD")) allowed.Add("HEAD");
            response.Content.Headers.Allow.Clear();
            foreach (var verb in allowed.Order()) response.Content.Headers.Allow.Add(verb);
            return response;
        }
        var endpoint = match.Endpoints.TryGetValue(method, out var exact) ? exact : match.Endpoints["GET"];
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < endpoint.Template.Segments.Length; i++)
        {
            var parameters = endpoint.Template.Segments[i].Parameters;
            for (var p = 0; p < parameters.Count; p++)
            {
                var value = i < captures.Count ? captures[i][p] : parameters[p].Default;
                if (!string.IsNullOrEmpty(value)) values.Add(parameters[p].Name, value);
            }
        }
        var context = new RouteContext(request, values, cancellationToken);
        if (endpoint.RequireAuthorization && (AuthorizeAsync is null || !await AuthorizeAsync(context)))
            return new(HttpStatusCode.Unauthorized);
        var result = await endpoint.Handler(context);
        if (method == "HEAD")
        {
            var headers = result.Content?.Headers.Select(h => (h.Key, Values: h.Value.ToArray())).ToArray();
            result.Content?.Dispose();
            result.Content = new ByteArrayContent([]);
            if (headers is not null)
                foreach (var header in headers) result.Content.Headers.TryAddWithoutValidation(header.Key, header.Values);
        }
        return result;
    }

    private static Node? Find(Node node, string[] parts, int index, List<string[]> captures,
        string method, HashSet<string> allowed)
    {
        if (index == parts.Length)
        {
            foreach (var verb in node.Endpoints.Keys) allowed.Add(verb);
            return node.Endpoints.ContainsKey(method) || (method == "HEAD" && node.Endpoints.ContainsKey("GET")) ? node : null;
        }
        foreach (var (segment, child) in node.Children)
        {
            var value = segment.CatchAll ? string.Join('/', parts[index..]) : parts[index];
            var captured = segment.Capture(value);
            if (captured is null) continue;
            captures.Add(captured);
            var result = Find(child, parts, segment.CatchAll ? parts.Length : index + 1, captures, method, allowed);
            if (result is not null) return result;
            captures.RemoveAt(captures.Count - 1);
        }
        return null;
    }
}
