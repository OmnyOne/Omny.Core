using System.Text;
using System.Text.RegularExpressions;

namespace Omny.Core.Routing;

internal sealed record RouteParameter(string Name, string? Default, bool Optional, bool CatchAll);

internal sealed class RouteSegment
{
    public required string Key { get; init; }
    public required int Precedence { get; init; }
    public string? Literal { get; init; }
    public Regex? Pattern { get; init; }
    public List<RouteParameter> Parameters { get; init; } = [];
    public bool CanOmit => Parameters.Count == 1 && Literal is null
        && (Parameters[0].Optional || Parameters[0].Default is not null || Parameters[0].CatchAll)
        && Precedence != 1;
    public bool CatchAll => Parameters.Count == 1 && Parameters[0].CatchAll;

    public static RouteSegment Parse(string text)
    {
        var regex = new StringBuilder("^");
        var key = new StringBuilder();
        var literal = new StringBuilder();
        var parameters = new List<RouteParameter>();
        var literalLength = 0;
        for (var i = 0; i < text.Length;)
        {
            if (i + 1 < text.Length && (text.AsSpan(i, 2).SequenceEqual("{{") || text.AsSpan(i, 2).SequenceEqual("}}")))
            {
                literal.Append(text[i]); i += 2; continue;
            }
            if (text[i] != '{')
            {
                if (text[i] == '}') throw new ArgumentException("Unmatched route brace.");
                literal.Append(text[i++]); continue;
            }
            var end = i + 1;
            var depth = 0;
            for (; end < text.Length; end++)
            {
                if (text[end] == '(') depth++;
                if (text[end] == ')') depth--;
                if (text[end] == '}' && depth == 0) break;
            }
            if (end == text.Length || depth != 0) throw new ArgumentException("Unclosed route parameter or constraint.");
            var token = text[(i + 1)..end];
            var catchAll = token.StartsWith('*');
            token = token.TrimStart('*');
            var optional = token.EndsWith('?');
            if (optional) token = token[..^1];
            var equals = -1;
            var constraintDepth = 0;
            for (var t = 0; t < token.Length; t++)
            {
                if (token[t] == '(') constraintDepth++;
                else if (token[t] == ')') constraintDepth--;
                else if (token[t] == '=' && constraintDepth == 0) { equals = t; break; }
            }
            var defaultValue = equals < 0 ? null : token[(equals + 1)..];
            if (equals >= 0) token = token[..equals];
            // Constraints are syntax only; conversion to handler parameter types still applies.
            var colon = token.IndexOf(':');
            var name = colon < 0 ? token : token[..colon];
            if (string.IsNullOrWhiteSpace(name) || name.Any(c => !char.IsLetterOrDigit(c) && c != '_'))
                throw new ArgumentException("Invalid route parameter name.");
            if (optional && defaultValue is not null) throw new ArgumentException("A parameter cannot be optional and have a default.");
            if (parameters.Count > 0 && literal.Length == 0) throw new ArgumentException("Adjacent route parameters need a separator.");
            var prefix = literal.ToString();
            literalLength += prefix.Length;
            var group = $"(?<p{parameters.Count}>.+?)";
            if (optional && prefix.Length > 0)
            {
                if (end != text.Length - 1 || !prefix.EndsWith('.'))
                    throw new ArgumentException("An optional complex parameter must end the segment and follow a dot.");
                regex.Append(Regex.Escape(prefix[..^1])).Append("(?:\\.").Append(group).Append(")?");
                key.Append(prefix[..^1].ToUpperInvariant()).Append(".{?}");
            }
            else
            {
                regex.Append(Regex.Escape(prefix)).Append(group);
                key.Append(prefix.ToUpperInvariant()).Append(catchAll ? "{*}" : "{}");
            }
            literal.Clear();
            parameters.Add(new(name, defaultValue, optional, catchAll));
            i = end + 1;
        }
        regex.Append(Regex.Escape(literal.ToString())).Append('$');
        key.Append(literal.ToString().ToUpperInvariant());
        literalLength += literal.Length;
        if (parameters.Count == 0)
            return new() { Key = "L:" + key, Literal = literal.ToString(), Precedence = 0 };
        if (parameters.Any(p => p.CatchAll) && (parameters.Count != 1 || literalLength != 0))
            throw new ArgumentException("A catch-all must occupy a whole segment.");
        return new()
        {
            Key = "P:" + key, Parameters = parameters,
            Precedence = parameters[0].CatchAll ? 3 : literalLength > 0 ? 1 : 2,
            Pattern = new Regex(regex.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.RightToLeft,
                TimeSpan.FromSeconds(1))
        };
    }

    public string[]? Capture(string text)
    {
        if (Literal is not null) return string.Equals(Literal, text, StringComparison.OrdinalIgnoreCase) ? [] : null;
        if (CatchAll) return [text];
        var match = Pattern!.Match(text);
        return match.Success ? Parameters.Select((p, i) => match.Groups[$"p{i}"].Success
            ? match.Groups[$"p{i}"].Value : p.Default ?? "").ToArray() : null;
    }
}

internal sealed class RouteTemplate
{
    public RouteSegment[] Segments { get; }
    public RouteTemplate(string template)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (template.StartsWith("~/")) template = template[1..];
        var path = template.Trim('/');
        if (path.Contains("//")) throw new ArgumentException("Empty route segments are not supported.");
        Segments = path.Length == 0 ? [] : path.Split('/').Select(RouteSegment.Parse).ToArray();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < Segments.Length; i++)
        {
            foreach (var parameter in Segments[i].Parameters)
                if (!names.Add(parameter.Name)) throw new ArgumentException("Route parameter names must be unique.");
            if (Segments[i].CatchAll && i != Segments.Length - 1)
                throw new ArgumentException("A catch-all must be the last segment.");
            if (Segments[i].CanOmit && Segments.Skip(i + 1).Any(s => !s.CanOmit))
                throw new ArgumentException("Optional/default segments must trail required segments.");
        }
    }
}
