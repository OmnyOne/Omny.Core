using Omny.Core.Tenancy;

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
