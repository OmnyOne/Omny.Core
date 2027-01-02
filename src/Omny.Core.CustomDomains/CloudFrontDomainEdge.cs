using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon.CertificateManager;
using Amazon.CertificateManager.Model;
using Amazon.CloudFront;
using Amazon.CloudFront.Model;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;

namespace Omny.Core.CustomDomains;

/// <summary>The multi-tenant distribution that a deployment created, as it published it.</summary>
public sealed record CloudFrontDomainSettings(string DistributionId, string ConnectionGroupId, string RoutingEndpoint)
{
    /// <summary>Names the parameter that holds these. A deployment without custom domains does not set it.</summary>
    public const string ParameterVariable = "OMNY_CUSTOM_DOMAINS_PARAMETER";

    public static CloudFrontDomainSettings Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        string Read(string name) => document.RootElement.GetProperty(name).GetString() is { Length: > 0 } value
            ? value : throw new InvalidOperationException($"The custom domain settings lack {name}.");
        return new(Read("distributionId"), Read("connectionGroupId"), Read("routingEndpoint"));
    }
}

/// <summary>Each custom domain is one CloudFront distribution tenant with a certificate that CloudFront manages.</summary>
public sealed class CloudFrontDomainEdge(IAmazonCloudFront cloudFront, IAmazonCertificateManager certificates,
    Func<CancellationToken, ValueTask<CloudFrontDomainSettings>> settings) : ICustomDomainEdge
{
    private volatile CloudFrontDomainSettings? loaded;

    /// <summary>
    /// Custom domains for this deployment, or null when it has none. CloudFront and its certificates are in us-east-1.
    /// </summary>
    public static ICustomDomains? FromEnvironment(HttpClient? http = null)
    {
        var parameter = Environment.GetEnvironmentVariable(CloudFrontDomainSettings.ParameterVariable);
        if (string.IsNullOrWhiteSpace(parameter)) return null;
        var parameters = new AmazonSimpleSystemsManagementClient();
        var edge = new CloudFrontDomainEdge(new AmazonCloudFrontClient(Amazon.RegionEndpoint.USEast1),
            new AmazonCertificateManagerClient(Amazon.RegionEndpoint.USEast1), async cancellationToken =>
                CloudFrontDomainSettings.Parse((await parameters.GetParameterAsync(
                    new GetParameterRequest { Name = parameter }, cancellationToken)).Parameter.Value));
        return new CustomDomains(edge, new DnsOverHttpsLookup(http ?? new() { Timeout = TimeSpan.FromSeconds(5) }));
    }

    private async ValueTask<CloudFrontDomainSettings> SettingsAsync(CancellationToken cancellationToken) =>
        loaded ??= await settings(cancellationToken);

    public async ValueTask<string> TargetAsync(CancellationToken cancellationToken) =>
        (await SettingsAsync(cancellationToken)).RoutingEndpoint;

    public async ValueTask<EdgeDomain?> FindAsync(string domain, CancellationToken cancellationToken)
    {
        var current = await SettingsAsync(cancellationToken);
        GetDistributionTenantByDomainResponse response;
        try
        {
            response = await cloudFront.GetDistributionTenantByDomainAsync(
                new GetDistributionTenantByDomainRequest { Domain = domain }, cancellationToken);
        }
        catch (EntityNotFoundException) { return null; }
        var tenant = response.DistributionTenant;
        var found = new EdgeDomain(tenant.Id, response.ETag, tenant.Enabled == true, tenant.Status == "Deployed",
            AttachedCertificate: tenant.Customizations?.Certificate?.Arn,
            Foreign: tenant.DistributionId != current.DistributionId);
        if (found.Foreign) return found;
        try
        {
            var details = (await cloudFront.GetManagedCertificateDetailsAsync(
                new GetManagedCertificateDetailsRequest { Identifier = tenant.Id }, cancellationToken)).ManagedCertificateDetails;
            return found with
            {
                CertificateStatus = details.CertificateStatus?.Value,
                IssuedCertificate = details.CertificateArn
            };
        }
        // Nothing was requested for this tenant, so asking for a certificate is the next step.
        catch (EntityNotFoundException) { return found with { CertificateStatus = "failed" }; }
    }

    public async ValueTask<bool> CreateAsync(string domain, CancellationToken cancellationToken)
    {
        var current = await SettingsAsync(cancellationToken);
        try
        {
            await cloudFront.CreateDistributionTenantAsync(new CreateDistributionTenantRequest
            {
                DistributionId = current.DistributionId,
                ConnectionGroupId = current.ConnectionGroupId,
                Name = TenantName(domain),
                Domains = [new DomainItem { Domain = domain }],
                Enabled = true,
                ManagedCertificateRequest = Certificate(domain)
            }, cancellationToken);
            return true;
        }
        catch (CNAMEAlreadyExistsException) { return false; }
        // Another request for the same domain created it first.
        catch (EntityAlreadyExistsException) { return true; }
    }

    public async ValueTask RequestCertificateAsync(EdgeDomain found, string domain, CancellationToken cancellationToken) =>
        await cloudFront.UpdateDistributionTenantAsync(new UpdateDistributionTenantRequest
        {
            Id = found.Id, IfMatch = found.Version, ManagedCertificateRequest = Certificate(domain)
        }, cancellationToken);

    public async ValueTask AttachCertificateAsync(EdgeDomain found, string certificate, CancellationToken cancellationToken) =>
        await cloudFront.UpdateDistributionTenantAsync(new UpdateDistributionTenantRequest
        {
            Id = found.Id, IfMatch = found.Version,
            Customizations = new Customizations { Certificate = new Amazon.CloudFront.Model.Certificate { Arn = certificate } }
        }, cancellationToken);

    public async ValueTask SetEnabledAsync(EdgeDomain found, bool enabled, CancellationToken cancellationToken) =>
        await cloudFront.UpdateDistributionTenantAsync(new UpdateDistributionTenantRequest
        {
            Id = found.Id, IfMatch = found.Version, Enabled = enabled
        }, cancellationToken);

    public async ValueTask DeleteAsync(EdgeDomain found, CancellationToken cancellationToken)
    {
        await cloudFront.DeleteDistributionTenantAsync(
            new DeleteDistributionTenantRequest { Id = found.Id, IfMatch = found.Version }, cancellationToken);
        if ((found.AttachedCertificate ?? found.IssuedCertificate) is not { } certificate) return;
        try
        {
            await certificates.DeleteCertificateAsync(
                new DeleteCertificateRequest { CertificateArn = certificate }, cancellationToken);
        }
        catch (Amazon.CertificateManager.Model.ResourceNotFoundException) { }
        // The tenant is gone either way. An unused certificate costs nothing.
        catch (Amazon.CertificateManager.Model.ResourceInUseException)
        {
            Console.Error.WriteLine($"Certificate {certificate} is still in use. Delete it later.");
        }
    }

    internal static string TenantName(string domain) =>
        "domain-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(domain)))[..40];

    private static ManagedCertificateRequest Certificate(string domain) => new()
    {
        PrimaryDomainName = domain,
        ValidationTokenHost = ValidationTokenHost.Cloudfront,
        CertificateTransparencyLoggingPreference = Amazon.CloudFront.CertificateTransparencyLoggingPreference.Enabled
    };
}
