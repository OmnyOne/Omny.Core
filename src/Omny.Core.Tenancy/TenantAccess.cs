namespace Omny.Core.Tenancy;

/// <summary>Returns the full assignment for a tenant and subject. Null allows the next provider to answer.</summary>
public interface ITenantRoleAssignments
{
    ValueTask<IReadOnlyList<string>?> FindRolesAsync(Tenant tenant, TenantSubject subject, CancellationToken cancellationToken);
}

/// <summary>Lists who holds roles, so that a check over many members takes one lookup.</summary>
public interface ITenantRoleDirectory
{
    ValueTask<IReadOnlyList<TenantSubject>> FindSubjectsAsync(Tenant tenant, IReadOnlyList<string> roles,
        CancellationToken cancellationToken);
}

/// <summary>Mutates persisted tenant role assignments. Product services must authorize callers before invoking it.</summary>
public interface ITenantRoleManagement
{
    ValueTask AssignRoleAsync(Tenant tenant, TenantSubject subject, string role, CancellationToken cancellationToken);
    ValueTask RemoveRoleAsync(Tenant tenant, TenantSubject subject, string role, CancellationToken cancellationToken);
}

public sealed record TenantRoleAssignment(string TenantId, TenantSubject Subject, IReadOnlyList<string> Roles);

public sealed class TenantRoleAssignments(IEnumerable<TenantRoleAssignment> assignments) : ITenantRoleAssignments,
    ITenantRoleDirectory
{
    private readonly Dictionary<(string, TenantSubject), IReadOnlyList<string>> roles =
        assignments.ToDictionary(assignment => (assignment.TenantId, assignment.Subject),
            assignment => (IReadOnlyList<string>)assignment.Roles.ToArray());

    public ValueTask<IReadOnlyList<string>?> FindRolesAsync(Tenant tenant, TenantSubject subject, CancellationToken cancellationToken) =>
        ValueTask.FromResult(roles.GetValueOrDefault((tenant.Id, subject)));

    public ValueTask<IReadOnlyList<TenantSubject>> FindSubjectsAsync(Tenant tenant, IReadOnlyList<string> wanted,
        CancellationToken cancellationToken) => ValueTask.FromResult<IReadOnlyList<TenantSubject>>(roles
            .Where(entry => entry.Key.Item1 == tenant.Id && entry.Value.Intersect(wanted, StringComparer.Ordinal).Any())
            .Select(entry => entry.Key.Item2).ToArray());
}

public interface ITenantRolePermissions
{
    ValueTask<IReadOnlySet<string>?> FindPermissionsAsync(Tenant tenant, string role, CancellationToken cancellationToken);
}

public sealed record TenantPermissionCatalog(IReadOnlySet<string> Permissions,
    IReadOnlyDictionary<string, IReadOnlySet<string>> Roles);

public sealed class TenantAccess(TenantResolver<TenantPermissionCatalog> catalogs, ITenantRoleAssignments plugin,
    ITenantRoleAssignments? store = null, ITenantRolePermissions? permissionStore = null)
{
    public const string AdminRole = "admin";

    public async ValueTask<bool> AllowsAsync(TenantRegistration registration, TenantSubject subject, string permission,
        CancellationToken cancellationToken = default)
    {
        if (registration.Domain.Owner == subject)
            return true;

        var assignments = await plugin.FindRolesAsync(registration.Tenant, subject, cancellationToken);
        if (assignments is null && store is not null)
            assignments = await store.FindRolesAsync(registration.Tenant, subject, cancellationToken);
        if (assignments is null)
            return false;
        if (assignments.Contains(AdminRole, StringComparer.Ordinal))
            return true;

        var catalog = (await catalogs.ResolveAsync(registration.Tenant, cancellationToken))?.Value;
        if (catalog is null || !catalog.Permissions.Contains(permission))
            return false;
        foreach (var role in assignments)
        {
            var grants = catalog.Roles.GetValueOrDefault(role);
            if (grants is null && permissionStore is not null)
                grants = await permissionStore.FindPermissionsAsync(registration.Tenant, role, cancellationToken);
            if (grants?.Contains(permission) == true)
                return true;
        }
        return false;
    }
}
