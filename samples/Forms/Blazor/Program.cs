using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Omny.Core.Forms;
using Omny.Sample.Forms.Blazor;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#root");
builder.Services.AddScoped(_ => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });
builder.Services.AddScoped<FormClient>();
await builder.Build().RunAsync();
