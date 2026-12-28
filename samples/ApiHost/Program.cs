using Omny.Core.AspNet;
using Omny.Core.Tenancy;
using Omny.Core.Sql;
using Omny.Core.Web;
using Omny.Sample.Api;

var builder = WebApplication.CreateSlimBuilder(args);
builder.AddOmnyAspNetCore(omny =>
{
    omny.RequiredMigration = "003_scheduling.sql";
    omny.RequiredPlatformMigration = "007_revoke_auth_sessions.sql";
    omny.ReadinessSql = "SELECT 1 FROM visits WHERE 1 = 0";
});
builder.AddSample();

var app = builder.Build();
var endpoints = app.UseOmnyAspNetCore();
var services = app.Services;
var tenants = services.GetRequiredService<TenantDirectory>();
StatusApiOmnyEndpoints.Map(endpoints);
VisitsApiOmnyEndpoints.Map(endpoints, services.GetRequiredService<VisitsApi>());
Scheduling.Map(endpoints, tenants, services.GetRequiredService<ISql>());
TenantProfileEndpoints.Map(endpoints, tenants, TenantFeatures.Frontend());
var access = services.GetRequiredService<TenantAccess>();
endpoints.MapTenantPermission(tenants, access, "/api/access/courts", Omny.Core.Web.HttpMethod.Get, "courts.manage", AccessGranted);
endpoints.MapTenantPermission(tenants, access, "/api/access/season", Omny.Core.Web.HttpMethod.Get, "season.configure", AccessGranted);
if (app.Environment.IsDevelopment() && app.Configuration["OMNY_TEST_OIDC_ISSUER"] is not null)
    app.MapGet("/auth/test-callback", (RequestDelegate)(context => context.Response.WriteAsync("Test sign-in complete.")));
await app.RunAsync();

static ValueTask<ApiResponse> AccessGranted(ApiRequest request, CancellationToken token) =>
    ValueTask.FromResult(new ApiResponse(204, "") { CacheControl = "no-store" });
