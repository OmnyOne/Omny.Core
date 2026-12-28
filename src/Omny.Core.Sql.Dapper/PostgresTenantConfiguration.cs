using Omny.Core.Sql;
using Omny.Core.Tenancy;

namespace Omny.Core.Sql.Dapper;

public sealed class PostgresTenantConfiguration(ISql sql) : ITenantDefinitions, ITenantRoleAssignments, ITenantRolePermissions
{
    private static readonly Tenant Configuration = new("");

    public async ValueTask<TenantDomain?> FindDomainAsync(string domain, CancellationToken cancellationToken)
    {
        var matches = await sql.QueryAsync(Configuration,
            new("SELECT domain, tenant_id, owner_issuer, owner_subject FROM omny_tenant_domains WHERE domain = @domain",
                new SqlParameter("domain", domain)),
            row => new TenantDomain(row.GetString(0), row.GetString(1), new(row.GetString(2), row.GetString(3))), cancellationToken);
        return matches.SingleOrDefault();
    }

    public async ValueTask<Tenant?> FindTenantAsync(string id, CancellationToken cancellationToken)
    {
        var matches = await sql.QueryAsync(Configuration,
            new("SELECT id, COALESCE(type, ''), COALESCE(subtype, ''), COALESCE(time_zone, '') FROM omny_tenant_profiles WHERE id = @id",
                new SqlParameter("id", id)),
            row => new Tenant(row.GetString(0)) { Type = Optional(row.GetString(1)), Subtype = Optional(row.GetString(2)),
                TimeZone = Optional(row.GetString(3)) }, cancellationToken);
        return matches.SingleOrDefault();
    }

    public async ValueTask<IReadOnlyList<string>?> FindRolesAsync(Tenant tenant, TenantSubject subject,
        CancellationToken cancellationToken)
    {
        var matches = await sql.QueryAsync(Configuration, new("""
            SELECT COALESCE(r.role, '') FROM omny_tenant_assignments a
            LEFT JOIN omny_tenant_roles r USING (tenant_id, issuer, subject)
            WHERE a.tenant_id = @id AND a.issuer = @issuer AND a.subject = @subject
            """, new("id", tenant.Id), new("issuer", subject.Issuer), new("subject", subject.Subject)),
            row => row.GetString(0), cancellationToken);
        return matches.Count == 0 ? null : matches.Where(role => role.Length > 0).ToArray();
    }

    public async ValueTask<IReadOnlySet<string>?> FindPermissionsAsync(Tenant tenant, string role,
        CancellationToken cancellationToken)
    {
        var matches = await sql.QueryAsync(Configuration, new("""
            SELECT permission FROM omny_role_permissions WHERE tenant_id = @id AND role = @role
            """, new("id", tenant.Id), new("role", role)), row => row.GetString(0), cancellationToken);
        return new HashSet<string>(matches, StringComparer.Ordinal);
    }

    private static string? Optional(string value) => value.Length == 0 ? null : value;
}
