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

await Check("role holders are listed once and stay within their tenant", async () =>
{
    var holder = new TenantSubject("https://issuer.example.test", "holder");
    var roles = new TenantRoleAssignments([
        new("first", holder, ["editor", "reviewer"]),
        new("first", new(holder.Issuer, "reader"), ["reader"]),
        new("second", new(holder.Issuer, "other"), ["editor"])]);
    var found = await roles.FindSubjectsAsync(new Tenant("first"), ["editor", "reviewer"], default);
    Equal(1, found.Count);
    Equal(holder, found[0]);
});

await Check("a request loads each value once and the shared cache serves later requests", async () =>
{
    var store = new MemoryCacheStore();
    var inner = new CountingRoles();
    var roles = new CachedTenantRoles(inner, inner, inner, inner, new TenantCache(store));
    var subject = new TenantSubject("https://issuer.example.test", "member");
    var tenant = new Tenant("club");
    inner.Roles = ["staff"];
    using (RequestCache.Begin())
    {
        await roles.FindRolesAsync(tenant, subject, default);
        await roles.FindRolesAsync(tenant, subject, default);
    }
    using (RequestCache.Begin())
        Equal("staff", (await roles.FindRolesAsync(tenant, subject, default))![0]);
    Equal(1, inner.Loads);
    Equal(2, store.Reads);

    using (RequestCache.Begin())
    {
        await roles.FindRolesAsync(tenant, subject, default);
        await roles.AssignRoleAsync(tenant, subject, "admin", default);
        Equal("admin", (await roles.FindRolesAsync(tenant, subject, default))![0]);
    }
    Equal(2, inner.Loads);
});

await Check("a load that started before a change cannot put the old value back", async () =>
{
    var store = new MemoryCacheStore();
    var cache = new TenantCache(store);
    var release = new TaskCompletionSource<Tenant?>();
    var slow = cache.GetAsync<Tenant>("key", TimeSpan.FromMinutes(1), TestJson.Default.Tenant,
        async () => await release.Task, default).AsTask();
    await cache.ChangeAsync("key", () => ValueTask.CompletedTask, default);
    release.SetResult(new Tenant("old"));
    await slow;
    var current = await cache.GetAsync<Tenant>("key", TimeSpan.FromMinutes(1), TestJson.Default.Tenant,
        () => ValueTask.FromResult<Tenant?>(new Tenant("new")), default);
    Equal("new", current!.Id);
});

await Check("an unreadable cache loads from the source and an unreachable one stops a change", async () =>
{
    var cache = new TenantCache(new MemoryCacheStore { Unavailable = true });
    var tenant = await cache.GetAsync<Tenant>("key", TimeSpan.FromMinutes(1), TestJson.Default.Tenant,
        () => ValueTask.FromResult<Tenant?>(new Tenant("club")), default);
    Equal("club", tenant!.Id);
    var changed = false;
    await Throws<IOException>(async () => await cache.ChangeAsync("key", () => { changed = true; return ValueTask.CompletedTask; }, default));
    Equal(false, changed);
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

[System.Text.Json.Serialization.JsonSerializable(typeof(Tenant))]
sealed partial class TestJson : System.Text.Json.Serialization.JsonSerializerContext;

sealed class MemoryCacheStore : ITenantCacheStore
{
    private readonly Dictionary<string, (string? Value, string Version)> items = [];
    public bool Unavailable { get; init; }
    public int Reads { get; private set; }

    public ValueTask<TenantCacheRead?> ReadAsync(string key, CancellationToken cancellationToken)
    {
        Reads++;
        if (Unavailable) return ValueTask.FromResult<TenantCacheRead?>(null);
        var found = items.TryGetValue(key, out var item);
        return ValueTask.FromResult<TenantCacheRead?>(found ? new(item.Value, item.Version) : new(null, null));
    }

    public ValueTask FillAsync(string key, string value, string? version, TimeSpan lifetime, CancellationToken cancellationToken)
    {
        if ((items.TryGetValue(key, out var item) ? item.Version : null) == version)
            items[key] = (value, Guid.NewGuid().ToString());
        return ValueTask.CompletedTask;
    }

    public ValueTask InvalidateAsync(string key, CancellationToken cancellationToken)
    {
        if (Unavailable) throw new IOException("The cache is unreachable.");
        items[key] = (null, Guid.NewGuid().ToString());
        return ValueTask.CompletedTask;
    }
}

sealed class CountingRoles : ITenantRoleAssignments, ITenantRoleManagement, ITenantRolePermissions, ITenantRoleDirectory
{
    public string[] Roles { get; set; } = [];
    public int Loads { get; private set; }

    public ValueTask<IReadOnlyList<string>?> FindRolesAsync(Tenant tenant, TenantSubject subject, CancellationToken cancellationToken)
    {
        Loads++;
        return ValueTask.FromResult<IReadOnlyList<string>?>(Roles);
    }

    public ValueTask AssignRoleAsync(Tenant tenant, TenantSubject subject, string role, CancellationToken cancellationToken)
    {
        Roles = [role];
        return ValueTask.CompletedTask;
    }

    public ValueTask RemoveRoleAsync(Tenant tenant, TenantSubject subject, string role, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;
    public ValueTask<IReadOnlySet<string>?> FindPermissionsAsync(Tenant tenant, string role, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IReadOnlySet<string>?>(null);
    public ValueTask<IReadOnlyList<TenantSubject>> FindSubjectsAsync(Tenant tenant, IReadOnlyList<string> roles,
        CancellationToken cancellationToken) => ValueTask.FromResult<IReadOnlyList<TenantSubject>>([]);
}
