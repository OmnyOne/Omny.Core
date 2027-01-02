namespace Omny.Core.Tenancy;

/// <summary>
/// The address that each person's identity provider last said was verified. Browser sign-in records it, so that an
/// application can use an address the person has proved they receive, instead of one that they type.
/// </summary>
public interface IVerifiedEmails
{
    ValueTask SaveAsync(TenantSubject subject, string email, CancellationToken cancellationToken);
    ValueTask<string?> FindAsync(TenantSubject subject, CancellationToken cancellationToken);
}
