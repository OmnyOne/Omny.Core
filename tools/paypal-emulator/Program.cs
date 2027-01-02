using Omny.Core.Payments.Testing;

// A local stand-in for PayPal. It listens on loopback only and must never be deployed.
var builder = WebApplication.CreateSlimBuilder(args);
var address = new Uri(builder.Configuration["OMNY_PAYPAL_EMULATOR_URL"] ?? "http://127.0.0.1:5091");
if (!address.IsLoopback) throw new InvalidOperationException("The PayPal emulator only listens on loopback.");
builder.WebHost.UseUrls(address.GetLeftPart(UriPartial.Authority));
var emulator = new PayPalEmulator { BaseAddress = address };
var app = builder.Build();
app.Run(async context =>
{
    var request = context.Request;
    using var reader = new StreamReader(request.Body);
    var response = emulator.Handle(new(request.Method, request.Path.Value ?? "/", request.QueryString.Value ?? "",
        name => request.Headers.TryGetValue(name, out var value) ? value.ToString() : null,
        await reader.ReadToEndAsync(context.RequestAborted)));
    context.Response.StatusCode = response.Status;
    context.Response.ContentType = response.ContentType;
    if (response.Location is { } location) context.Response.Headers.Location = location;
    await context.Response.WriteAsync(response.Body, context.RequestAborted);
});
await app.RunAsync();
