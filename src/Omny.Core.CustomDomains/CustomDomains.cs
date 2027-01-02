namespace Omny.Core.CustomDomains;

public enum CustomDomainStatus
{
    /// <summary>A DNS record that the domain's owner adds is missing or wrong.</summary>
    AwaitingDns,
    IssuingCertificate,
    /// <summary>The certificate is issued, and the edge is starting to serve it.</summary>
    Activating,
    Live,
    /// <summary>Another deployment or account already serves the domain.</summary>
    Unavailable
}

public sealed record DnsRecord(string Type, string Name, string Value);

public sealed record CustomDomainState(CustomDomainStatus Status, string? Detail = null);

public interface ICustomDomains
{
    /// <summary>The records that the domain's owner has to add. They stay until the domain is live.</summary>
    ValueTask<IReadOnlyList<DnsRecord>> RecordsAsync(string domain, string token, CancellationToken cancellationToken);

    /// <summary>
    /// Takes the domain as far towards live as it can without waiting. Call it again until the state is
    /// <see cref="CustomDomainStatus.Live"/>. Nothing happens for a caller whose token is not in the domain's DNS.
    /// </summary>
    ValueTask<CustomDomainState> AdvanceAsync(string domain, string token, CancellationToken cancellationToken);

    /// <summary>Stops serving the domain. Returns false until it is gone, and the caller then calls again.</summary>
    ValueTask<bool> RemoveAsync(string domain, CancellationToken cancellationToken);
}

/// <summary>What the edge holds for a domain.</summary>
/// <param name="CertificateStatus">CloudFront's status of the certificate that it was asked to issue.</param>
/// <param name="IssuedCertificate">That certificate, once it is issued.</param>
/// <param name="AttachedCertificate">The certificate that the domain is served with.</param>
/// <param name="Foreign">Something other than this deployment serves the domain, so it must be left alone.</param>
public sealed record EdgeDomain(string Id, string Version, bool Enabled, bool Deployed, string? CertificateStatus = null,
    string? IssuedCertificate = null, string? AttachedCertificate = null, bool Foreign = false);

public interface ICustomDomainEdge
{
    /// <summary>The name that every custom domain's CNAME points at.</summary>
    ValueTask<string> TargetAsync(CancellationToken cancellationToken);
    ValueTask<EdgeDomain?> FindAsync(string domain, CancellationToken cancellationToken);
    /// <summary>Returns false when something else already serves the domain.</summary>
    ValueTask<bool> CreateAsync(string domain, CancellationToken cancellationToken);
    ValueTask RequestCertificateAsync(EdgeDomain found, string domain, CancellationToken cancellationToken);
    ValueTask AttachCertificateAsync(EdgeDomain found, string certificate, CancellationToken cancellationToken);
    ValueTask SetEnabledAsync(EdgeDomain found, bool enabled, CancellationToken cancellationToken);
    /// <summary>Deletes a disabled domain and its certificate.</summary>
    ValueTask DeleteAsync(EdgeDomain found, CancellationToken cancellationToken);
}

/// <summary>Reads public DNS. A name without such a record has an empty answer.</summary>
public interface IDnsLookup
{
    ValueTask<IReadOnlyList<string>> TxtAsync(string name, CancellationToken cancellationToken);
    ValueTask<IReadOnlyList<string>> CnameAsync(string name, CancellationToken cancellationToken);
}

/// <summary>
/// Every domain shares one routing name, so a CNAME to it says nothing about who asked for it. Only a token that the
/// domain's owner adds does, and it is checked on every call.
/// </summary>
public sealed class CustomDomains(ICustomDomainEdge edge, IDnsLookup dns) : ICustomDomains
{
    public const string ChallengeLabel = "_omny-challenge";

    public async ValueTask<IReadOnlyList<DnsRecord>> RecordsAsync(string domain, string token,
        CancellationToken cancellationToken) =>
    [
        new("TXT", $"{ChallengeLabel}.{domain}", token),
        new("CNAME", domain, await edge.TargetAsync(cancellationToken))
    ];

    public async ValueTask<CustomDomainState> AdvanceAsync(string domain, string token, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        var answers = await dns.TxtAsync($"{ChallengeLabel}.{domain}", cancellationToken);
        if (!answers.Contains(token, StringComparer.Ordinal))
            return new(CustomDomainStatus.AwaitingDns, "The TXT record was not found yet.");

        var found = await edge.FindAsync(domain, cancellationToken);
        if (found is { Foreign: true }) return Unavailable();
        if (found is { Enabled: false })
        {
            await edge.SetEnabledAsync(found, true, cancellationToken);
            return new(CustomDomainStatus.Activating);
        }
        if (found is { AttachedCertificate: not null })
            return new(found.Deployed ? CustomDomainStatus.Live : CustomDomainStatus.Activating);
        // Issuance does not attach the certificate. Until this does, the edge serves the domain over HTTP only.
        if (found is { CertificateStatus: "issued", IssuedCertificate: { } certificate })
        {
            await edge.AttachCertificateAsync(found, certificate, cancellationToken);
            return new(CustomDomainStatus.Activating);
        }
        var failed = found?.CertificateStatus is "failed" or "validation-timed-out" or "expired" or "revoked";
        if (found is not null && !failed) return new(CustomDomainStatus.IssuingCertificate);

        // A certificate is validated over the CNAME, so asking before it resolves would only fail.
        var target = await edge.TargetAsync(cancellationToken);
        var aliases = await dns.CnameAsync(domain, cancellationToken);
        if (!aliases.Any(alias => alias.TrimEnd('.').Equals(target, StringComparison.OrdinalIgnoreCase)))
            return new(CustomDomainStatus.AwaitingDns, "The CNAME record was not found yet.");
        if (found is null)
        {
            if (!await edge.CreateAsync(domain, cancellationToken)) return Unavailable();
        }
        else await edge.RequestCertificateAsync(found, domain, cancellationToken);
        return new(CustomDomainStatus.IssuingCertificate);

        static CustomDomainState Unavailable() =>
            new(CustomDomainStatus.Unavailable, "Another service already serves this domain.");
    }

    public async ValueTask<bool> RemoveAsync(string domain, CancellationToken cancellationToken)
    {
        var found = await edge.FindAsync(domain, cancellationToken);
        if (found is null or { Foreign: true }) return true;
        // A domain is disabled, and that change deployed, before it can be deleted.
        if (found.Enabled)
        {
            await edge.SetEnabledAsync(found, false, cancellationToken);
            return false;
        }
        if (!found.Deployed) return false;
        await edge.DeleteAsync(found, cancellationToken);
        return true;
    }
}
