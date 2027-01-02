using System.Globalization;

namespace Omny.Core.CustomDomains;

public static class CustomDomainName
{
    /// <summary>
    /// Returns the lowercase ASCII form of a domain that a customer may bring, or null. Names under the deployment's own
    /// domain are refused, because the deployment already serves them.
    /// </summary>
    public static string? Normalize(string? input, string? ownDomain = null)
    {
        var name = input?.Trim().TrimEnd('.') ?? "";
        if (name.Length == 0) return null;
        try { name = new IdnMapping().GetAscii(name).ToLowerInvariant(); }
        catch (ArgumentException) { return null; }
        var labels = name.Split('.');
        if (name.Length > 253 || labels.Length < 2 || labels.Any(label => label.Length is 0 or > 63
                || label[0] == '-' || label[^1] == '-' || label.Any(letter => !char.IsAsciiLetterOrDigit(letter) && letter != '-'))
            || !labels[^1].Any(char.IsAsciiLetter) || labels[^1] is "localhost" or "local" or "internal"
            || Under(name, "cloudfront.net") || Under(name, "amazonaws.com") || Under(name, "on.aws"))
            return null;
        return ownDomain is { Length: > 0 } && Under(name, ownDomain.TrimEnd('.').ToLowerInvariant()) ? null : name;
    }

    private static bool Under(string name, string domain) =>
        name == domain || name.EndsWith("." + domain, StringComparison.Ordinal);
}
