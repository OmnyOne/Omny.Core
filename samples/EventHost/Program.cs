using System.Diagnostics;
using Omny.Core.Telemetry;
using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.Lambda.Core;
using Amazon.Lambda.RuntimeSupport;
using Amazon.Lambda.Serialization.SystemTextJson;
using Amazon.SQS;
using Omny.Core.Events;
using Omny.Core.Events.Postgres;
using Omny.Core.Events.Sqs;
using Omny.Core.Sql.Dapper;
using Omny.Core.Tenancy;
using Omny.Sample.Api;

var primary = Environment.GetEnvironmentVariable("OMNY_DATABASE")
    ?? throw new InvalidOperationException("OMNY_DATABASE is required.");
var overrides = JsonSerializer.Deserialize(Environment.GetEnvironmentVariable("OMNY_TENANT_DATABASES_JSON") ?? "{}",
    LambdaJson.Default.DictionaryStringString) ?? new();
var databases = new TenantDatabases(primary, (tenant, _) => ValueTask.FromResult(overrides.GetValueOrDefault(tenant.Id)));
var events = new PostgresEvents(new PostgresSql(databases));
var statements = new VisitStatements();
var consumer = Environment.GetEnvironmentVariable("OMNY_EVENT_CONSUMER") ?? "default";
using var tracer = OmnyTracing.CreateOmnyTracer($"omny-event-{consumer}");
using var sqs = new AmazonSQSClient();
var transport = SqsEvents.FromEnvironment(sqs);

async Task<BatchResponse> HandleAsync(Invocation request, ILambdaContext context)
{
    using var activity = DurableEvents.Tracing.StartActivity(consumer == "recovery" ? "outbox recovery" : "sqs batch",
        ActivityKind.Consumer);
    activity?.SetTag("faas.invocation_id", context.AwsRequestId);
    using var timeout = new CancellationTokenSource(
        context.RemainingTime > TimeSpan.FromMilliseconds(500)
            ? context.RemainingTime - TimeSpan.FromMilliseconds(500) : TimeSpan.Zero);
    if (request.Recover && consumer == "recovery")
    {
        foreach (var database in new[] { new Tenant("") }.Concat(overrides.Keys.Select(tenant => new Tenant(tenant))))
            await events.DispatchAsync(database, transport, limit: 50, cancellationToken: timeout.Token);
        return new([]);
    }

    if (request.Records is null || consumer == "recovery")
        throw new InvalidOperationException("Expected an SQS event batch.");

    var failures = new List<BatchFailure>();
    var handledTenants = new HashSet<Tenant>();
    foreach (var message in request.Records)
    {
        try
        {
            var envelope = DurableEvents.Deserialize(message.Body);
            await events.ConsumeAsync(envelope, context.AwsRequestId, consumer,
                session => VisitEvents.Register(session, statements), timeout.Token);
            handledTenants.Add(new Tenant(envelope.TenantId));
        }
        catch (Exception error)
        {
            context.Logger.LogError($"Event delivery failed for SQS message {message.MessageId}: {error.GetType().Name}");
            failures.Add(new(message.MessageId));
        }
    }
    using var dispatchDeadline = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
    dispatchDeadline.CancelAfter(TimeSpan.FromSeconds(2));
    foreach (var tenant in handledTenants)
    {
        try
        {
            await events.DispatchAsync(tenant, transport, context.AwsRequestId, cancellationToken: dispatchDeadline.Token);
        }
        catch (Exception error)
        {
            context.Logger.LogWarning($"Deferred outbox delivery for {context.AwsRequestId}: {error.GetType().Name}");
            break;
        }
    }
    return new(failures.ToArray());
}

using var bootstrap = LambdaBootstrapBuilder.Create<Invocation, BatchResponse>(HandleAsync, new SourceGeneratorLambdaJsonSerializer<LambdaJson>()).Build();
await bootstrap.RunAsync();

internal sealed record Invocation(
    [property: JsonPropertyName("Records")] QueueMessage[]? Records,
    [property: JsonPropertyName("recover")] bool Recover = false);
internal sealed record QueueMessage(
    [property: JsonPropertyName("messageId")] string MessageId,
    [property: JsonPropertyName("body")] string Body);
internal sealed record BatchFailure([property: JsonPropertyName("itemIdentifier")] string ItemIdentifier);
internal sealed record BatchResponse([property: JsonPropertyName("batchItemFailures")] BatchFailure[] BatchItemFailures);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Invocation))]
[JsonSerializable(typeof(BatchResponse))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class LambdaJson : JsonSerializerContext;
