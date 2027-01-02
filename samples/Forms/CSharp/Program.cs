using Microsoft.Extensions.FileProviders;
using Omny.Core.AspNet;
using Omny.Core.Forms.Web;
using Omny.Core.Tenancy;
using Omny.Sample.Forms;

var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.UseUrls($"http://127.0.0.1:{Environment.GetEnvironmentVariable("PORT") ?? "5180"}");
var app = builder.Build();

var tenant = new Tenant("sample");
var tenants = new DomainTenants([new("localhost", tenant), new("127.0.0.1", tenant)]);
var programs = new Programs();
// This sample has no sign-in, so everyone is a manager. A real host supplies its authentication here and passes
// FormEndpoints.TenantPermissions(tenants, access) below.
var endpoints = app.MapOmnyApis(authorize: (_, _) => ValueTask.FromResult(true));
programs.Map(endpoints, tenant.Id);
FormEndpoints.Map(endpoints, tenants, programs.Forms, (_, _, _, _) => ValueTask.FromResult(true));
app.MapGet("/health", () => "ready");

var sample = Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, ".."));
var site = new PhysicalFileProvider(Path.GetFullPath(Environment.GetEnvironmentVariable("OMNY_SITE") ?? Path.Combine(sample, "React/dist")));
app.MapGet("/site.css", () => Results.File(Path.Combine(sample, "site.css"), "text/css"));
// Blazor WebAssembly publishes file types that ASP.NET Core does not know.
app.UseStaticFiles(new StaticFileOptions { FileProvider = site, ServeUnknownFileTypes = true });
app.MapFallbackToFile("index.html", new StaticFileOptions { FileProvider = site });
app.Run();
