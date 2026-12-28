using Omny.Core.Tenancy;

namespace Omny.Sample.Api;

public static class TenantFeatures
{
    public static TenantResolver<string> Frontend() => new([
        new(TenantScope.ForType("tennis"), "tennis"),
        new(TenantScope.ForSubtype("tennis", "seasonal"), "seasonal-tennis")
    ]);

    public static TenantResolver<TenantPermissionCatalog> Permissions() => new([
        new(TenantScope.Default, Catalog([])),
        new(TenantScope.ForType("tennis"), Catalog(["courts.manage"])),
        new(TenantScope.ForSubtype("tennis", "seasonal"), Catalog(["courts.manage", "season.configure"]))
    ]);

    private static TenantPermissionCatalog Catalog(string[] permissions) => new(
        new HashSet<string>(permissions, StringComparer.Ordinal),
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal));
}
