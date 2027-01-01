using System.Net;
using System.Text;
using Omny.Core.Forms;
using Omny.Core.Forms.Web;
using Omny.Core.Tenancy;
using Omny.Core.Web;

/// <summary>Connects a real FormClient to the mapped endpoints, without a web server.</summary>
internal sealed class Host : HttpMessageHandler, IHttpEndpoints
{
    public static readonly FormField[] Fields =
    [
        new() { Id = "group", Type = FormFieldTypes.Select, Label = "Group", Required = true, Options = Options(["a", "b"]), Locked = true, Pinned = true },
        new()
        {
            Id = "place", Type = FormFieldTypes.Select, Label = "Place", Required = true, OptionsFrom = new("places", "group"),
            EnabledWhen = FormCondition.Answered("group"), Locked = true, Pinned = true
        },
        new()
        {
            Id = "time", Type = FormFieldTypes.Select, Label = "Time", Required = true, OptionsFrom = new("times", "group", "place"),
            EnabledWhen = FormCondition.Answered("place"), Locked = true, Pinned = true
        }
    ];

    private readonly List<(string[] Pattern, string Method, bool Protected, ApiHandler Handler)> routes = [];

    public List<(string Group, string Place, string Time)> Slots { get; } = [("a", "north", "9"), ("a", "south", "10"), ("b", "north", "11")];
    public bool IsManager { get; set; } = true;
    public string Domain { get; set; } = "one.test";
    public FormService Forms { get; }
    public HttpClient Http { get; }
    public FormClient Client { get; }

    private Host()
    {
        Forms = new FormService(new MemoryFormStore(), new Dictionary<string, FormOptionSource>
        {
            ["places"] = (query, _) => ValueTask.FromResult(Options(
                Slots.Where(slot => slot.Group == query.Answers["group"].Text).Select(slot => slot.Place))),
            ["times"] = (query, _) => ValueTask.FromResult(Options(
                Slots.Where(slot => slot.Group == query.Answers["group"].Text && slot.Place == query.Answers["place"].Text).Select(slot => slot.Time)))
        });
        FormEndpoints.Map(this, new DomainTenants([new("one.test", new Tenant("one")), new("two.test", new Tenant("two"))]), Forms,
            (_, _, _, _) => ValueTask.FromResult(IsManager));
        Http = new HttpClient(this) { BaseAddress = new("http://host.test/") };
        Client = new FormClient(Http);
    }

    public static async Task<Host> CreateAsync()
    {
        var host = new Host();
        var created = await host.Forms.CreateAsync("one", new("signup", "Sign up", Fields, "longText", "checkbox", "content"));
        return created.Status == FormStatus.Accepted ? host : throw new InvalidOperationException(created.Errors?[0].Message);
    }

    public void Map(string pattern, Omny.Core.Web.HttpMethod methods, bool requireAuthorization, ApiHandler handler) =>
        routes.Add((pattern.Split('/'), ApiMethods.Names(methods).Single(), requireAuthorization, handler));

    public async Task<int> StatusAsync(string path, string? body = null)
    {
        using var response = body is null ? await Http.GetAsync(path) : await Http.PostAsync(path, new StringContent(body));
        return (int)response.StatusCode;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var parts = request.RequestUri!.AbsolutePath.Split('/').Select(Uri.UnescapeDataString).ToArray();
        foreach (var route in routes.Where(route => route.Method == request.Method.Method && route.Pattern.Length == parts.Length))
        {
            var pairs = route.Pattern.Zip(parts).ToArray();
            if (pairs.Any(pair => !pair.First.StartsWith('{') && pair.First != pair.Second)) continue;
            var values = pairs.Where(pair => pair.First.StartsWith('{')).ToDictionary(pair => pair.First.Trim('{', '}'), pair => pair.Second);
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var response = await route.Handler(new(Domain, request.RequestUri.AbsolutePath, "", null, body, values), cancellationToken);
            return new((HttpStatusCode)response.Status) { Content = new StringContent(response.Body, Encoding.UTF8, "application/json") };
        }
        return new(HttpStatusCode.NotFound);
    }

    public bool IsProtected(string method, string suffix) =>
        routes.Single(route => route.Method == method && string.Join('/', route.Pattern) == "/api/forms/{formId}" + suffix).Protected;

    private static IReadOnlyList<FormOption> Options(IEnumerable<string> values) => [.. values.Distinct().Select(value => new FormOption(value, value))];
}
