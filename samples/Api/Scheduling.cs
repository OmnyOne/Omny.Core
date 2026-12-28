using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Omny.Core.Sql;
using Omny.Core.Tenancy;
using Omny.Core.Web;
using HttpMethod = Omny.Core.Web.HttpMethod;

namespace Omny.Sample.Api;

public static class Scheduling
{
    public static void Map(IHttpEndpoints endpoints, ITenantDirectory tenants, ISql configurationDatabase,
        bool useSqlite = false)
    {
        var rules = new TenantResolver<SchedulePolicy>([
            new(TenantScope.Default, new("all-year", 30, 14)),
            new(TenantScope.ForType("tennis"), new("all-year", 60, 14)),
            new(TenantScope.ForSubtype("tennis", "seasonal"), new("seasonal", 90, 7))
        ], new SchedulePolicyStore(configurationDatabase, useSqlite));

        ApiHandler preview = (request, token) => Preview(request, "court", rules, token);
        ApiHandler seasonal = (request, token) => Preview(request, "seasonal-court", rules, token);
        ApiHandler customer = (request, token) => Preview(request, "customer-court", rules, token);
        ApiHandler policy = async (request, token) =>
        {
            var resolved = await rules.ResolveAsync(request.Tenant!, token);
            return Json(new(resolved!.Scope.Key, resolved.Value.SlotMinutes, resolved.Value.AdvanceDays, null, null));
        };

        endpoints.MapTenant(tenants, "/api/scheduling/rules", HttpMethod.Get,
            new([new(TenantScope.Default, policy)]), requireAuthorization: false);
        endpoints.MapTenant(tenants, "/api/scheduling/courts/{date}", HttpMethod.Get, new TenantResolver<ApiHandler>([
            new(TenantScope.ForType("tennis"), preview),
            new(TenantScope.ForSubtype("tennis", "seasonal"), seasonal),
            new(TenantScope.ForTenant("sample-alternate"), customer)
        ]), requireAuthorization: false);
    }

    private static async ValueTask<ApiResponse> Preview(ApiRequest request, string route,
        TenantResolver<SchedulePolicy> rules, CancellationToken token)
    {
        if (!request.RouteValues.TryGetValue("date", out var value)
            || !DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return new(400, "Use a date in yyyy-MM-dd format.");

        var resolved = await rules.ResolveAsync(request.Tenant!, token);
        var policy = resolved!.Value;
        return Json(new(resolved.Scope.Key, policy.SlotMinutes, policy.AdvanceDays, route, policy.IsOpen(date)));
    }

    private static ApiResponse Json(ScheduleResponse response) =>
        ApiResponse.Json(JsonSerializer.Serialize(response, ScheduleJson.Default.ScheduleResponse));
}

internal sealed record SchedulePolicy(string Calendar, long SlotMinutes, long AdvanceDays)
{
    public bool IsOpen(DateOnly date) => Calendar switch
    {
        "all-year" => true,
        "seasonal" => date.Month is >= 4 and <= 10,
        _ => throw new InvalidOperationException("Unknown scheduling calendar.")
    };
}

internal sealed class SchedulePolicyStore(ISql database, bool useSqlite) : ITenantRuleStore<SchedulePolicy>
{
    private static readonly Tenant ConfigurationTenant = new("");

    public async ValueTask<IReadOnlyList<TenantRule<SchedulePolicy>>> ReadAsync(Tenant tenant, CancellationToken token)
    {
        var scopes = TenantScope.For(tenant).ToArray();
        var parameters = scopes.Select((scope, index) => new SqlParameter("scope" + index, scope.Key)).ToArray();
        var placeholders = string.Join(", ", parameters.Select(parameter => useSqlite ? "?" : "@" + parameter.Name));
        var rows = await database.QueryAsync(ConfigurationTenant,
            new($"SELECT scope_key, calendar, slot_minutes, advance_days FROM scheduling_overrides WHERE scope_key IN ({placeholders})",
                parameters),
            row => (Key: row.GetString(0), Policy: new SchedulePolicy(row.GetString(1), row.GetInt64(2), row.GetInt64(3))),
            token);
        return rows.Select(row => new TenantRule<SchedulePolicy>(scopes.Single(scope => scope.Key == row.Key), row.Policy))
            .ToArray();
    }
}

internal sealed record ScheduleResponse(string Scope, long SlotMinutes, long AdvanceDays, string? Route, bool? Open);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ScheduleResponse))]
internal partial class ScheduleJson : JsonSerializerContext;
