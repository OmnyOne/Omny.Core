using System.Text;
using System.Text.Json;

namespace Omny.Core.CustomDomains;

/// <summary>.NET cannot ask for TXT or CNAME records itself, so this asks a public resolver over HTTPS.</summary>
public sealed class DnsOverHttpsLookup(HttpClient http, Uri? resolver = null) : IDnsLookup
{
    private const int Cname = 5, Txt = 16;
    private readonly Uri resolver = resolver ?? new("https://cloudflare-dns.com/dns-query");

    public ValueTask<IReadOnlyList<string>> TxtAsync(string name, CancellationToken cancellationToken) =>
        QueryAsync(name, Txt, cancellationToken);

    public ValueTask<IReadOnlyList<string>> CnameAsync(string name, CancellationToken cancellationToken) =>
        QueryAsync(name, Cname, cancellationToken);

    private async ValueTask<IReadOnlyList<string>> QueryAsync(string name, int type, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri(resolver, $"?name={Uri.EscapeDataString(name)}&type={type}"));
        request.Headers.Accept.ParseAdd("application/dns-json");
        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        // 0 is success and 3 is a name that does not exist. Anything else is a failure to look, not an empty answer.
        var status = json.RootElement.GetProperty("Status").GetInt32();
        if (status is not (0 or 3)) throw new HttpRequestException($"The DNS lookup of {name} failed with status {status}.");
        if (!json.RootElement.TryGetProperty("Answer", out var answers)) return [];
        return answers.EnumerateArray().Where(answer => answer.GetProperty("type").GetInt32() == type)
            .Select(answer => answer.GetProperty("data").GetString() ?? "")
            .Select(data => type == Txt ? Unquote(data) : data).ToArray();
    }

    /// <summary>A TXT record is one or more quoted strings, which together are its value.</summary>
    internal static string Unquote(string data)
    {
        if (!data.StartsWith('"')) return data;
        var value = new StringBuilder();
        var quoted = false;
        for (var index = 0; index < data.Length; index++)
        {
            if (data[index] == '"') quoted = !quoted;
            else if (data[index] == '\\' && index + 1 < data.Length) value.Append(data[++index]);
            else if (quoted) value.Append(data[index]);
        }
        return value.ToString();
    }
}
