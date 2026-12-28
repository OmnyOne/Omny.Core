namespace Omny.Core.Tenancy;

public static class TenantTimeZones
{
    /// <summary>Converts an instant into the tenant's resource time zone, when configured.</summary>
    public static DateTimeOffset? ResourceTime(this Tenant tenant, DateTimeOffset instant) =>
        tenant.TimeZone is { } id ? TimeZoneInfo.ConvertTime(instant, TimeZoneInfo.FindSystemTimeZoneById(id)) : null;
}
