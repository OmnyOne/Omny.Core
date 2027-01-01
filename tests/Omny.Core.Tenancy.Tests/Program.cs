using Omny.Core.Tenancy;
using Omny.Core.Web;
using HttpMethod = Omny.Core.Web.HttpMethod;

var passed = 0;
await Check("tenant rules prefer specificity and plugin values at equal scope", async () =>
{
    var tenant = new Tenant("club") { Type = "tennis", Subtype = "seasonal" };
    var rules = new TenantResolver<string>([
        new(TenantScope.Default, "default plugin"),
        new(TenantScope.ForType("tennis"), "type plugin"),
        new(TenantScope.ForSubtype("tennis", "seasonal"), "subtype plugin")
    ], new RuleStore([new(TenantScope.ForType("tennis"), "type database")]));
    Equal("subtype plugin", (await rules.ResolveAsync(tenant))?.Value);

    var specificDatabase = new TenantResolver<string>([new(TenantScope.Default, "default plugin")],
        new RuleStore([new(TenantScope.ForTenant("club"), "tenant database")]));
    Equal("tenant database", (await specificDatabase.ResolveAsync(new Tenant("club")))?.Value);

    var sameScope = new TenantResolver<string>(
        [new(TenantScope.ForType("tennis"), "type plugin")],
        new RuleStore([new(TenantScope.ForType("tennis"), "type database")]));
    Equal("type plugin", (await sameScope.ResolveAsync(new Tenant("other") { Type = "tennis" }))?.Value);
});

await Check("duplicate persisted scopes and store failures propagate", async () =>
{
    var tenant = new Tenant("club");
    var duplicate = new TenantResolver<string>([], new RuleStore([
        new(TenantScope.Default, "one"), new(TenantScope.Default, "two")
    ]));
    await Throws<ArgumentException>(async () => await duplicate.ResolveAsync(tenant));
    var failing = new TenantResolver<string>([], new FailingRuleStore());
    await Throws<InvalidOperationException>(async () => await failing.ResolveAsync(tenant));
});

await Check("domain bindings normalize aliases and resolve plugin profiles before database profiles", async () =>
{
    var owner = new TenantSubject("https://issuer.test", "owner");
    var plugin = new TenantDefinitions(
        [new Tenant("club") { Type = "tennis", Subtype = "seasonal" }],
        [new TenantDomain("club.test", "club", owner)]);
    var store = new TenantDefinitions(
        [new Tenant("club") { Type = "football" }, new Tenant("stored")],
        [new TenantDomain("club.test", "stored", owner), new TenantDomain("alias.test", "stored", owner)]);
    var directory = new TenantDirectory(plugin, store);
    var direct = await directory.ResolveAsync("CLUB.TEST.");
    Equal("club", direct?.Tenant.Id);
    Equal("tennis", direct?.Tenant.Type);
    Equal("stored", (await directory.ResolveAsync("alias.test"))?.Tenant.Id);
});

await Check("configured stores are required to return valid tenant and domain pairs", async () =>
{
    var owner = new TenantSubject("https://issuer.test", "owner");
    var plugin = new TenantDefinitions([], []);
    var broken = new TenantDefinitions([], [new TenantDomain("bad.test", "missing", owner)]);
    await Throws<InvalidOperationException>(async () => await new TenantDirectory(plugin, broken).ResolveAsync("bad.test"));
    var badOwner = new TenantDefinitions([], [new TenantDomain("bad.test", "club", new("", "owner"))]);
    var profiles = new TenantDefinitions([new Tenant("club")], []);
    await Throws<InvalidOperationException>(async () => await new TenantDirectory(profiles, badOwner).ResolveAsync("bad.test"));
});

await Check("route customizations layer by scope over the shared handler and keep its authorization", async () =>
{
    TenantRouteHandler Wrap(string name) => async (request, next, token) =>
        new ApiResponse(200, $"{name}({(await next(request, token)).Body})");
    var routes = new RouteTable();
    var endpoints = new TenantCustomizedEndpoints(routes, new DomainTenants(new Dictionary<string, Tenant>
    {
        ["north.test"] = new("north") { Type = "venue", Subtype = "small" },
        ["south.test"] = new("south") { Type = "venue", Subtype = "small" },
        ["other.test"] = new("other")
    }), [
        new("/items", HttpMethod.Get, TenantScope.ForTenant("north"), Wrap("tenant")),
        new("/items", HttpMethod.Get, TenantScope.ForSubtype("venue", "small"), Wrap("subtype")),
        new("/closed", HttpMethod.Post, TenantScope.ForTenant("south"),
            (_, _, _) => ValueTask.FromResult(new ApiResponse(403, "closed")))
    ]);
    endpoints.Map("/items", HttpMethod.Get, true, (_, _) => ValueTask.FromResult(new ApiResponse(200, "shared")));
    endpoints.Map("/items", HttpMethod.Post, true, (_, _) => ValueTask.FromResult(new ApiResponse(200, "created")));
    Throw<InvalidOperationException>(endpoints.Verify);
    endpoints.Map("/closed", HttpMethod.Post, false, (_, _) => ValueTask.FromResult(new ApiResponse(200, "open")));
    endpoints.Verify();

    Equal("tenant(subtype(shared))", await routes.CallAsync(HttpMethod.Get, "/items", "north.test"));
    Equal("subtype(shared)", await routes.CallAsync(HttpMethod.Get, "/items", "south.test"));
    Equal("shared", await routes.CallAsync(HttpMethod.Get, "/items", "other.test"));
    Equal("shared", await routes.CallAsync(HttpMethod.Get, "/items", "unknown.test"));
    Equal("created", await routes.CallAsync(HttpMethod.Post, "/items", "north.test"));
    Equal("closed", await routes.CallAsync(HttpMethod.Post, "/closed", "south.test"));
    Equal(true, routes.Requires(HttpMethod.Get, "/items"));
    Equal(false, routes.Requires(HttpMethod.Post, "/closed"));
});

await Check("one scope can customize a route only once", () =>
{
    TenantRouteHandler shared = (request, next, token) => next(request, token);
    Throw<ArgumentException>(() => _ = new TenantCustomizedEndpoints(new RouteTable(), new DomainTenants([]), [
        new("/items", HttpMethod.Get, TenantScope.Default, shared),
        new("/items", HttpMethod.Get, TenantScope.Default, shared)
    ]));
    return Task.CompletedTask;
});

Console.WriteLine($"PASS {passed} tenancy contract checks");
return;

async Task Check(string name, Func<Task> test)
{
    await test();
    passed++;
    Console.WriteLine($"PASS {name}");
}

static void Equal<T>(T expected, T? actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
}

static async Task Throws<TException>(Func<Task> action) where TException : Exception
{
    try { await action(); }
    catch (TException) { return; }
    throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
}

static void Throw<TException>(Action action) where TException : Exception
{
    try { action(); }
    catch (TException) { return; }
    throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
}

sealed class RouteTable : IHttpEndpoints
{
    private readonly Dictionary<(HttpMethod, string), (bool Authorize, ApiHandler Handler)> routes = [];

    public void Map(string pattern, HttpMethod methods, bool requireAuthorization, ApiHandler handler) =>
        routes.Add((methods, pattern), (requireAuthorization, handler));

    public bool Requires(HttpMethod method, string pattern) => routes[(method, pattern)].Authorize;

    public async Task<string> CallAsync(HttpMethod method, string pattern, string host) =>
        (await routes[(method, pattern)].Handler(new ApiRequest(host, pattern, "", null, "",
            new Dictionary<string, string>()), CancellationToken.None)).Body;
}

sealed class RuleStore(IReadOnlyList<TenantRule<string>> rules) : ITenantRuleStore<string>
{
    public ValueTask<IReadOnlyList<TenantRule<string>>> ReadAsync(Tenant tenant, CancellationToken cancellationToken) =>
        ValueTask.FromResult(rules);
}

sealed class FailingRuleStore : ITenantRuleStore<string>
{
    public ValueTask<IReadOnlyList<TenantRule<string>>> ReadAsync(Tenant tenant, CancellationToken cancellationToken) =>
        ValueTask.FromException<IReadOnlyList<TenantRule<string>>>(new InvalidOperationException("store unavailable"));
}
