using System.Net;
using Omny.Core.CustomDomains;

const string Domain = "www.customer.example", Token = "token-1", Target = "d111.cloudfront.net";
var none = CancellationToken.None;

void Equal<T>(T expected, T actual, string message)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"{message} Expected {expected}, but got {actual}.");
}

var edge = new FakeEdge();
var dns = new FakeDns();
var domains = new CustomDomains(edge, dns);
async Task<CustomDomainStatus> Advance(string token = Token) => (await domains.AdvanceAsync(Domain, token, none)).Status;

var records = await domains.RecordsAsync(Domain, Token, none);
Equal($"TXT _omny-challenge.{Domain} {Token}|CNAME {Domain} {Target}",
    string.Join('|', records.Select(record => $"{record.Type} {record.Name} {record.Value}")), "Records.");

// A CNAME alone proves nothing, because every domain points at the same name.
dns.Cname = [Target + "."];
Equal(CustomDomainStatus.AwaitingDns, await Advance(), "Without the TXT record.");
dns.Txt = ["someone-else"];
Equal(CustomDomainStatus.AwaitingDns, await Advance(), "With another token.");
Equal(0, edge.Changes.Count, "Nothing may change without ownership.");

dns.Txt = [Token];
dns.Cname = [];
Equal(CustomDomainStatus.AwaitingDns, await Advance(), "Without the CNAME.");
Equal(0, edge.Changes.Count, "No certificate is requested before the CNAME resolves.");

dns.Cname = [Target.ToUpperInvariant() + "."];
Equal(CustomDomainStatus.IssuingCertificate, await Advance(), "Create.");
edge.Found = new("t1", "1", true, false, "pending-validation", "arn:cert");
Equal(CustomDomainStatus.IssuingCertificate, await Advance(), "Pending.");
edge.Found = edge.Found with { CertificateStatus = "issued", Deployed = true };
Equal(CustomDomainStatus.Activating, await Advance(), "Issued certificates must be attached.");
edge.Found = edge.Found with { AttachedCertificate = "arn:cert", Deployed = false };
Equal(CustomDomainStatus.Activating, await Advance(), "Deploying.");
edge.Found = edge.Found with { Deployed = true };
Equal(CustomDomainStatus.Live, await Advance(), "Live.");
Equal(CustomDomainStatus.AwaitingDns, await Advance("other"), "Another caller must not take over a live domain.");
Equal("create|attach arn:cert", string.Join('|', edge.Changes), "Changes.");

edge.Changes.Clear();
edge.Found = new("t1", "2", true, true, "validation-timed-out");
Equal(CustomDomainStatus.IssuingCertificate, await Advance(), "A failed certificate is requested again.");
edge.Found = new("t2", "1", true, true, Foreign: true);
Equal(CustomDomainStatus.Unavailable, await Advance(), "Foreign.");
Equal(true, await domains.RemoveAsync(Domain, none), "A foreign domain is left alone.");
Equal("request", string.Join('|', edge.Changes), "Changes.");

edge.Changes.Clear();
edge.Found = new("t1", "3", true, true);
Equal(false, await domains.RemoveAsync(Domain, none), "Disable first.");
edge.Found = edge.Found with { Enabled = false, Deployed = false };
Equal(false, await domains.RemoveAsync(Domain, none), "Wait for the change.");
edge.Found = edge.Found with { Deployed = true };
Equal(true, await domains.RemoveAsync(Domain, none), "Delete.");
Equal("enabled False|delete", string.Join('|', edge.Changes), "Removal.");

Equal("www.customer.example", CustomDomainName.Normalize(" WWW.Customer.Example. "), "Normalize.");
Equal("www.xn--bcher-kva.example", CustomDomainName.Normalize("www.bücher.example"), "Punycode.");
foreach (var bad in new[] { null, "", "localhost", "a.localhost", "https://a.example", "a.example/x", "*.a.example",
    "a..example", "-a.example", "10.0.0.1", "d111.cloudfront.net", "app.example.test", "club.app.example.test" })
    Equal(null, CustomDomainName.Normalize(bad, "app.example.test"), $"'{bad}' must be refused.");

var lookup = new DnsOverHttpsLookup(new HttpClient(new Answers("""
    {"Status":0,"Answer":[{"type":5,"data":"other.example."},{"type":16,"data":"\"to\" \"ken-1\""}]}
    """)));
Equal("token-1", (await lookup.TxtAsync("x.example", none)).Single(), "Split TXT strings are one value.");
Equal("other.example.", (await lookup.CnameAsync("x.example", none)).Single(), "CNAME.");
try
{
    await new DnsOverHttpsLookup(new HttpClient(new Answers("""{"Status":2}"""))).TxtAsync("x.example", none);
    throw new InvalidOperationException("A failed lookup must not read as an empty answer.");
}
catch (HttpRequestException) { }

var settings = CloudFrontDomainSettings.Parse("""{"distributionId":"E1","connectionGroupId":"cg_1","routingEndpoint":"d.cloudfront.net"}""");
Equal("cg_1", settings.ConnectionGroupId, "Settings.");
Console.WriteLine("Custom domain tests passed.");

sealed class FakeDns : IDnsLookup
{
    public IReadOnlyList<string> Txt = [], Cname = [];
    public ValueTask<IReadOnlyList<string>> TxtAsync(string name, CancellationToken cancellationToken) => ValueTask.FromResult(Txt);
    public ValueTask<IReadOnlyList<string>> CnameAsync(string name, CancellationToken cancellationToken) => ValueTask.FromResult(Cname);
}

sealed class FakeEdge : ICustomDomainEdge
{
    public EdgeDomain? Found;
    public List<string> Changes { get; } = [];
    public ValueTask<string> TargetAsync(CancellationToken cancellationToken) => ValueTask.FromResult("d111.cloudfront.net");
    public ValueTask<EdgeDomain?> FindAsync(string domain, CancellationToken cancellationToken) => ValueTask.FromResult(Found);
    public ValueTask<bool> CreateAsync(string domain, CancellationToken cancellationToken) { Changes.Add("create"); return ValueTask.FromResult(true); }
    public ValueTask RequestCertificateAsync(EdgeDomain found, string domain, CancellationToken cancellationToken) { Changes.Add("request"); return default; }
    public ValueTask AttachCertificateAsync(EdgeDomain found, string certificate, CancellationToken cancellationToken) { Changes.Add("attach " + certificate); return default; }
    public ValueTask SetEnabledAsync(EdgeDomain found, bool enabled, CancellationToken cancellationToken) { Changes.Add("enabled " + enabled); return default; }
    public ValueTask DeleteAsync(EdgeDomain found, CancellationToken cancellationToken) { Changes.Add("delete"); return default; }
}

sealed class Answers(string json) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
}
