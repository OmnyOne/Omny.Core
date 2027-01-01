using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Omny.Core.Forms;
using Omny.Core.Forms.Blazor;

Console.WriteLine($"PASS {Conformance.Run()} cases shared with TypeScript");

var host = await Host.CreateAsync();
var session = new FormSession(host.Client, "signup");
await session.LoadAsync();
var (group, place, time) = (session.Form!.Fields[0], session.Form.Fields[1], session.Form.Fields[2]);
Check(session.IsEnabled(group) && !session.IsEnabled(place) && !session.IsEnabled(time), "Dependent fields started enabled.");
await session.SetAnswerAsync("group", "a");
Check(session.OptionsFor(place).Select(option => option.Value).SequenceEqual(["north", "south"]) && !session.IsEnabled(time), "Places did not follow the group.");
await session.SetAnswerAsync("place", "south");
await session.SetAnswerAsync("time", "10");
await session.SetAnswerAsync("group", "b");
Check(session.Answers.Count == 1, "Changing the group kept answers that depended on it.");
Check(await session.SubmitAsync() is null && session.ErrorFor(place) == "Place is required.", "Incomplete answers were sent.");
await session.SetAnswerAsync("place", "north");
await session.SetAnswerAsync("time", "11");
var submissionId = await session.SubmitAsync();
var submission = (await host.Client.SubmissionsAsync("signup")).Single();
Check(submission.Id == submissionId && submission.Version == 1 && submission.Answers["time"].Text == "11", "The submission was not recorded.");
Console.WriteLine("PASS dependent options and submission");

host = await Host.CreateAsync();
session = new FormSession(host.Client, "signup");
await session.LoadAsync();
await session.SetAnswerAsync("group", "a");
await session.SetAnswerAsync("place", "south");
await session.SetAnswerAsync("time", "10");
host.Slots.RemoveAt(1);
Check(await session.SubmitAsync() is null && session.Answers.Count == 1
    && session.OptionsFor(session.Form!.Fields[1]).Single().Value == "north", "An option that ran out was not withdrawn.");
Console.WriteLine("PASS options that run out");

var editor = new FormEditorSession(host.Client, "signup");
await editor.LoadAsync();
editor.Remove("group");
editor.Move("time", -1);
editor.Update("time", field => field with { Label = "Changed" });
editor.Add("select");
Check(editor.Fields.SequenceEqual(editor.Form!.Fields), "The editor changed a field that the application locked.");
editor.Add("checkbox");
Check(!await editor.SaveAsync() && editor.ErrorFor(editor.Fields[3]) == "Enter a label.", "An unlabeled field was saved.");
editor.Update(editor.Fields[3].Id, field => field with { Label = "I agree", Required = true });
Check(await editor.SaveAsync() && editor.Form is { Version: 2 }, "The edit was not saved as a new version.");
Check((await host.Forms.VersionsAsync("one", "signup")).SequenceEqual([1, 2]) && (await host.Client.FindAsync("signup", 1))!.Fields.Count == 3,
    "The earlier version was not kept.");
await session.SetAnswerAsync("place", "north");
await session.SetAnswerAsync("time", "9");
Check(await session.SubmitAsync() is null && session.Form!.Version == 2 && session.Answers.Count == 3, "An open form did not move to the new version.");
await session.SetAnswerAsync(session.Form!.Fields[3].Id, true);
Check(await session.SubmitAsync() is not null, "The updated form was not accepted.");
Console.WriteLine("PASS versions");

host = await Host.CreateAsync();
var note = new FormField { Id = "note", Type = FormFieldTypes.LongText, Label = "Note" };
var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
    (await host.Forms.EditAsync("one", "signup", 1, [.. Host.Fields, note])).Status)));
Check(results.Order().SequenceEqual([FormStatus.Accepted, FormStatus.VersionChanged]), "Concurrent editors overwrote each other.");

host = await Host.CreateAsync();
FormField[] renamed = [Host.Fields[0] with { Label = "Team" }, .. Host.Fields[1..]];
Check((await host.Forms.EditAsync("one", "signup", 1, renamed)).Status == FormStatus.Invalid
    && (await host.Forms.PublishAsync("one", "signup", 1, renamed)).Status == FormStatus.Accepted, "Only the application can change a locked field.");
var unknownSource = await host.Forms.CreateAsync("one", new("other", "Other", [Host.Fields[1] with { EnabledWhen = null, OptionsFrom = new("missing") }]));
Check(unknownSource.Errors?.Single().Code == "source", "An unknown option source was accepted.");
Console.WriteLine("PASS editors and application changes");

host = await Host.CreateAsync();
var unlocked = JsonSerializer.Serialize(new FormEditRequest
{
    BaseVersion = 1, Fields = [.. Host.Fields.Select(field => field with { Locked = false, Pinned = false })]
}, FormJson.Default.FormEditRequest);
Check(await host.StatusAsync("api/forms/signup/versions", unlocked) == 422, "A forged unlock was accepted.");
Check(await host.StatusAsync("api/forms/signup/versions", """{"baseVersion":1,"fields":[{}]}""") == 422, "An empty field was not reported.");
Check(await host.StatusAsync("api/forms/signup/versions", """{"baseVersion":9,"fields":[]}""") == 409
    && await host.StatusAsync("api/forms/signup/submissions", """{"version":2,"answers":{}}""") == 409, "A stale version was accepted.");
foreach (var body in new[] { "{", "[]", "{}", """{"baseVersion":"1","fields":[]}""", """{"baseVersion":1,"fields":[null]}""", """{"baseVersion":1,"fields":[{"id":null}]}""" })
    Check(await host.StatusAsync("api/forms/signup/versions", body) == 400, $"Malformed JSON was not rejected: {body}");
Check(await host.StatusAsync("api/forms/signup/options/place", "{}") == 400 && await host.StatusAsync("api/forms/signup/options/group", """{"answers":{}}""") == 404,
    "The options route accepted a bad request.");
Check(host.IsProtected("POST", "/versions") && host.IsProtected("GET", "/versions") && host.IsProtected("GET", "/versions/{version}")
    && host.IsProtected("GET", "/submissions") && !host.IsProtected("GET", "") && !host.IsProtected("POST", "/submissions"), "Route protection is wrong.");
host.Domain = "two.test";
Check(await host.StatusAsync("api/forms/signup") == 404, "A form was visible to another tenant.");
host.Domain = "one.test";
host.IsManager = false;
Check(await host.StatusAsync("api/forms/signup") == 200 && await host.StatusAsync("api/forms/signup/versions", unlocked) == 403
    && await host.StatusAsync("api/forms/signup/submissions") == 403 && await host.StatusAsync("api/forms/signup/versions/1") == 403, "Permissions were not applied.");
Console.WriteLine("PASS endpoints");

await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
Task<string> Render<T>() where T : IComponent => renderer.Dispatcher.InvokeAsync(async () =>
    (await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(new Dictionary<string, object?>
        { ["Client"] = host.Client, ["FormId"] = "signup" }))).ToHtmlString());
var html = await Render<OmnyForm>();
Check(html.Split("<select").Length == 4 && html.Split("disabled").Length == 3, "The form did not disable its two dependent fields.");
html = await Render<OmnyFormEditor>();
Check(html.Split("Set by the application").Length == 4 && !html.Contains("Remove") && !html.Contains("Move up") && html.Contains("Add long text"),
    "The editor offered to change a locked field.");
Console.WriteLine("PASS Blazor components");

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
