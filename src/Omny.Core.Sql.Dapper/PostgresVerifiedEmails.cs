using Omny.Core.Sql;
using Omny.Core.Tenancy;

namespace Omny.Core.Sql.Dapper;

public sealed class PostgresVerifiedEmails(ISql sql) : IVerifiedEmails
{
    private static readonly Tenant Configuration = new("");

    public async ValueTask SaveAsync(TenantSubject subject, string email, CancellationToken cancellationToken) =>
        await sql.ExecuteAsync(Configuration, new("""
            INSERT INTO omny_verified_emails (oidc_issuer, subject_id, email) VALUES (@issuer, @subject, @email)
            ON CONFLICT (oidc_issuer, subject_id) DO UPDATE SET email = EXCLUDED.email, verified_at = now()
            """, new("issuer", subject.Issuer), new("subject", subject.Subject), new("email", email)), cancellationToken);

    public async ValueTask<string?> FindAsync(TenantSubject subject, CancellationToken cancellationToken) =>
        (await sql.QueryAsync(Configuration, new("""
            SELECT email FROM omny_verified_emails WHERE oidc_issuer = @issuer AND subject_id = @subject
            """, new("issuer", subject.Issuer), new("subject", subject.Subject)),
            row => row.GetString(0), cancellationToken)).SingleOrDefault();
}
