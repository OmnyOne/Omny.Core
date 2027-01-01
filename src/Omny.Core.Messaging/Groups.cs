using Omny.Core.Sql;
using Omny.Core.Tenancy;

namespace Omny.Core.Messaging;

/// <summary>
/// Named groups of members. Writes take the caller's session, so a product can change its own rows in the same transaction.
/// </summary>
public static class Groups
{
    public static async ValueTask SaveAsync(ISql session, Tenant tenant, Guid groupId, string name,
        CancellationToken cancellationToken = default) =>
        await session.ExecuteAsync(tenant, new SqlStatement("""
            INSERT INTO omny_groups (tenant_id, id, name) VALUES (@tenant, @id, @name)
            ON CONFLICT (tenant_id, id) DO UPDATE SET name = excluded.name
            """, new("tenant", tenant.Id), new("id", groupId), new("name", name)), cancellationToken);

    /// <returns>False when the member is already in the group.</returns>
    public static async ValueTask<bool> AddMemberAsync(ISql session, Tenant tenant, Guid groupId, Guid memberId,
        Guid? addedBy, DateTimeOffset at, CancellationToken cancellationToken = default) =>
        await session.ExecuteAsync(tenant, new SqlStatement("""
            INSERT INTO omny_group_members (tenant_id, id, group_id, member_id, added_by, added_at)
            VALUES (@tenant, @id, @group, @member, @by, @at)
            ON CONFLICT (tenant_id, group_id, member_id) WHERE removed_at IS NULL DO NOTHING
            """, new("tenant", tenant.Id), new("id", Guid.NewGuid()), new("group", groupId), new("member", memberId),
            new("by", addedBy), new("at", at)), cancellationToken) > 0;

    /// <returns>False when the member is not in the group.</returns>
    public static async ValueTask<bool> RemoveMemberAsync(ISql session, Tenant tenant, Guid groupId, Guid memberId,
        DateTimeOffset at, CancellationToken cancellationToken = default) =>
        await session.ExecuteAsync(tenant, new SqlStatement("""
            UPDATE omny_group_members SET removed_at = @at
            WHERE tenant_id = @tenant AND group_id = @group AND member_id = @member AND removed_at IS NULL
            """, new("tenant", tenant.Id), new("group", groupId), new("member", memberId), new("at", at)),
            cancellationToken) > 0;
}
