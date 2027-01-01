using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Omny.Core.Forms;
using Omny.Core.Web;
using HttpMethod = Omny.Core.Web.HttpMethod;

namespace Omny.Sample.Forms;

// ../TypeScript/programs.ts is the same application in TypeScript.

public sealed record Session(string AgeGroup, string Location, string Time);
public sealed record RegistrationProgram(string Id, string Name, IReadOnlyList<Session> Sessions);
public sealed record NewProgram(string Name, IReadOnlyList<Session> Sessions);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(NewProgram))]
[JsonSerializable(typeof(RegistrationProgram[]))]
internal sealed partial class ProgramJson : JsonSerializerContext;

public sealed class Programs
{
    /// <summary>What the application owns: who is registering, and the age group, location and time it offers.</summary>
    private static readonly FormField[] RegistrationFields =
    [
        new() { Id = "participant", Type = FormFieldTypes.ShortText, Label = "Participant name", Required = true, Locked = true, Pinned = true },
        new()
        {
            Id = "ageGroup", Type = FormFieldTypes.Select, Label = "Age group", Required = true, Locked = true, Pinned = true,
            OptionsFrom = new("program.ageGroups")
        },
        new()
        {
            Id = "location", Type = FormFieldTypes.Select, Label = "Location", Required = true, Locked = true, Pinned = true,
            Help = "Choose an age group to see its locations.",
            OptionsFrom = new("program.locations", "ageGroup"), EnabledWhen = FormCondition.Answered("ageGroup")
        },
        new()
        {
            Id = "time", Type = FormFieldTypes.Select, Label = "Time", Required = true, Locked = true, Pinned = true,
            Help = "Choose a location to see its times.",
            OptionsFrom = new("program.times", "ageGroup", "location"), EnabledWhen = FormCondition.Answered("location")
        }
    ];

    private readonly ConcurrentDictionary<string, RegistrationProgram> programs = new();

    public FormService Forms { get; }

    public Programs() => Forms = new FormService(new MemoryFormStore(), new Dictionary<string, FormOptionSource>
    {
        ["program.ageGroups"] = (query, _) => Options(query, session => session.AgeGroup, _ => true),
        ["program.locations"] = (query, _) => Options(query, session => session.Location,
            session => session.AgeGroup == query.Answers["ageGroup"].Text),
        ["program.times"] = (query, _) => Options(query, session => session.Time,
            session => session.AgeGroup == query.Answers["ageGroup"].Text && session.Location == query.Answers["location"].Text)
    });

    public void Map(IHttpEndpoints endpoints, string tenantId)
    {
        endpoints.Map("/api/programs", HttpMethod.Get, false, (_, _) => ValueTask.FromResult(ApiResponse.Json(
            JsonSerializer.Serialize([.. programs.Values], ProgramJson.Default.RegistrationProgramArray))));
        endpoints.Map("/api/programs", HttpMethod.Post, true, async (request, token) =>
        {
            if (Read(request.Body) is not { } input)
                return new(400, "Enter a name and at least one complete session.");
            var program = await CreateAsync(tenantId, input, token);
            return ApiResponse.Json(JsonSerializer.Serialize(program, ProgramJson.Default.RegistrationProgram), 201);
        });
    }

    /// <summary>Creates a program and its registration form.</summary>
    private async ValueTask<RegistrationProgram> CreateAsync(string tenantId, NewProgram input, CancellationToken cancellationToken)
    {
        var program = new RegistrationProgram(Guid.NewGuid().ToString(), input.Name, input.Sessions);
        var created = await Forms.CreateAsync(tenantId, new(program.Id, $"{program.Name} registration", RegistrationFields,
            FormFieldTypes.ShortText, FormFieldTypes.LongText, FormFieldTypes.Checkbox, FormFieldTypes.Content), cancellationToken);
        if (created.Status != FormStatus.Accepted)
            throw new InvalidOperationException("The registration form could not be created.");
        programs[program.Id] = program;
        return program;
    }

    private ValueTask<IReadOnlyList<FormOption>> Options(FormOptionQuery query, Func<Session, string> pick, Func<Session, bool> matches) =>
        ValueTask.FromResult<IReadOnlyList<FormOption>>([.. (programs.GetValueOrDefault(query.FormId)?.Sessions ?? [])
            .Where(matches).Select(pick).Distinct().Select(value => new FormOption(value, value))]);

    private static NewProgram? Read(string body)
    {
        try
        {
            var input = JsonSerializer.Deserialize(body, ProgramJson.Default.NewProgram);
            if (input is null || input.Sessions.Contains(null!)) return null;
            input = new(input.Name.Trim(), [.. input.Sessions.Select(session =>
                new Session(session.AgeGroup.Trim(), session.Location.Trim(), session.Time.Trim()))]);
            return input.Name != "" && input.Sessions.Count > 0
                && input.Sessions.All(session => session is { AgeGroup.Length: > 0, Location.Length: > 0, Time.Length: > 0 }) ? input : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
