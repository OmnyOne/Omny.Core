using Omny.Core.Sql;
using Omny.Core.Tenancy;

namespace Omny.Sample.Api;

public sealed class PostgresBrowserSessions(ISql sql) : IBrowserSessionStore
{
    private static readonly Tenant Configuration = new("");

    public async ValueTask CreateAsync(SessionScope scope, string hash, TenantSubject subject, CancellationToken token) =>
        await sql.ExecuteAsync(Configuration, new("SELECT omny_create_auth_session(@hash, @tenant, @domain, @issuer, @subject)",
            new("hash", hash), new("tenant", scope.TenantId), new("domain", scope.Domain),
            new("issuer", subject.Issuer), new("subject", subject.Subject)), token);

    public async ValueTask<TenantSubject?> FindAsync(SessionScope scope, string hash, CancellationToken token)
    {
        var matches = await sql.QueryAsync(Configuration,
            Statement("SELECT oidc_issuer, subject_id FROM omny_find_auth_session(@hash, @tenant, @domain)", scope, hash),
            row => new TenantSubject(row.GetString(0), row.GetString(1)), token);
        return matches.SingleOrDefault();
    }

    public async ValueTask<bool> RotateAsync(SessionScope scope, string hash, string nextHash, CancellationToken token)
    {
        var rotated = await sql.QueryAsync(Configuration,
            new("SELECT omny_refresh_auth_session(@hash, @next_hash, @tenant, @domain)::int::bigint",
                new("hash", hash), new("next_hash", nextHash), new("tenant", scope.TenantId), new("domain", scope.Domain)),
            row => row.GetInt64(0), token);
        return rotated.Single() == 1;
    }

    public async ValueTask RemoveAsync(SessionScope scope, string hash, CancellationToken token) =>
        await sql.ExecuteAsync(Configuration, Statement("SELECT omny_remove_auth_session(@hash, @tenant, @domain)", scope, hash), token);

    private static SqlStatement Statement(string command, SessionScope scope, string hash) =>
        new(command, new("hash", hash), new("tenant", scope.TenantId), new("domain", scope.Domain));
}
