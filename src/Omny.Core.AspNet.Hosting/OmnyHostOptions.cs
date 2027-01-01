using Omny.Core.Events;
using Omny.Core.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Omny.Core.AspNet;

public sealed class OmnyAspNetCoreOptions
{
    internal OmnyAspNetCoreOptions(IServiceCollection services) => Services = services;

    /// <summary>Register or replace application services before platform defaults are added.</summary>
    public IServiceCollection Services { get; }
    public string ServiceName { get; set; } = "omny-api";
    public string? RequiredMigration { get; set; }
    public string? RequiredPlatformMigration { get; set; }
    public string? ReadinessSql { get; set; }
    public bool? EnableOpenApi { get; set; }
    /// <summary>
    /// Refuse browser sign-in unless the identity provider says that the person's email address is verified. Every tenant's
    /// provider then has to send the <c>email_verified</c> claim in its ID token.
    /// </summary>
    public bool RequireVerifiedEmail { get; set; }
}

public delegate DurableEventHandlers OmnyEventHandlers(IServiceProvider services, ISql transaction);
