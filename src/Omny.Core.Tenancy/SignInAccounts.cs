namespace Omny.Core.Tenancy;

/// <summary>Creates sign-in accounts for people whom a tenant invites, for user pools that do not let them sign up.</summary>
public interface ISignInAccounts
{
    /// <summary>
    /// Makes sure that the person can sign in with this email address. Returns false when the tenant's accounts are not
    /// managed here, such as when it has an identity provider of its own.
    /// </summary>
    ValueTask<bool> EnsureAsync(Tenant tenant, string email, CancellationToken cancellationToken);
}

/// <summary>For hosts without a managed user pool.</summary>
public sealed class UnmanagedSignInAccounts : ISignInAccounts
{
    public ValueTask<bool> EnsureAsync(Tenant tenant, string email, CancellationToken cancellationToken) => ValueTask.FromResult(false);
}
