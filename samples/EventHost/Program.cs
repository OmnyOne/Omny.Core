using Omny.Core.Events.Sql;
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
var recoveryDatabases = new[] { new Tenant("") }.Concat(overrides.DistinctBy(entry => entry.Value, StringComparer.Ordinal)
    .Where(entry => !string.Equals(entry.Value, primary, StringComparison.Ordinal)).Select(entry => new Tenant(entry.Key))).ToArray();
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
    if (consumer == "recovery")
    {
        if (request.Logs is { Data.Length: > 0 } logs)
        {
            var sources = await LambdaOutboxRecovery.ReadSourceIdsAsync(logs.Data, timeout.Token);
            if (sources.Count == 0)
                return new([]);

            var requested = sources.ToArray();
            var retry = false;
            foreach (var database in recoveryDatabases)
            {
                var pending = await events.FindPendingSourcesAsync(database, requested, timeout.Token);
                foreach (var source in pending)
                {
                    var result = await events.FlushAsync(database, transport, source, limit: 50,
                        cancellationToken: timeout.Token);
                    retry |= result.State != OutboxFlushState.Drained;
                }
            }
            if (retry)
                throw new InvalidOperationException("Targeted outbox recovery left committed messages pending.");
            return new([]);
        }

        if (request.Recover)
        {
            foreach (var database in recoveryDatabases)
                await events.DispatchAsync(database, transport, limit: 50, cancellationToken: timeout.Token);
            return new([]);
        }
        throw new InvalidOperationException("Expected a CloudWatch Logs subscription batch or scheduled recovery signal.");
    }

    if (request.Records is null)
        throw new InvalidOperationException("Expected an SQS event batch.");

    var failures = new List<BatchFailure>();
    var handledTenants = new HashSet<Tenant>();
    try
    {
        foreach (var message in request.Records)
        {
            try
            {
                var envelope = DurableEvents.Deserialize(message.Body);
                handledTenants.Add(new Tenant(envelope.TenantId));
                await events.ConsumeAsync(envelope, context.AwsRequestId, consumer,
                    session => VisitEvents.Register(session, statements), timeout.Token);
            }
            catch (Exception error)
            {
                context.Logger.LogError($"OMNY_EVENT_HANDLER_FAILED source_id={context.AwsRequestId} message_id={message.MessageId} error_type={error.GetType().Name}");
                failures.Add(new(message.MessageId));
            }
        }
    }
    finally
    {
        var reason = failures.Count > 0 ? "handler_failed" : null;
        using var dispatchDeadline = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        dispatchDeadline.CancelAfter(TimeSpan.FromSeconds(2));
        foreach (var tenant in handledTenants)
        {
            try
            {
                var result = await events.FlushAsync(tenant, transport, context.AwsRequestId,
                    cancellationToken: dispatchDeadline.Token);
                if (result.State != OutboxFlushState.Drained)
                    reason = result.State == OutboxFlushState.SendFailed ? "send_failed" : "pending";
            }
            catch (Exception error)
            {
                reason = "flush_interrupted";
                context.Logger.LogWarning($"Outbox flush interrupted for {context.AwsRequestId}: {error.GetType().Name}");
                if (dispatchDeadline.IsCancellationRequested)
                    break;
            }
        }

        if (reason is not null)
            context.Logger.LogWarning(LambdaOutboxRecovery.Message(context.AwsRequestId, reason));
    }

    return new(failures.ToArray());
}

using var bootstrap = LambdaBootstrapBuilder.Create<Invocation, BatchResponse>(HandleAsync, new SourceGeneratorLambdaJsonSerializer<LambdaJson>()).Build();
await bootstrap.RunAsync();

internal sealed record Invocation(
    [property: JsonPropertyName("Records")] QueueMessage[]? Records,
    [property: JsonPropertyName("recover")] bool Recover = false,
    [property: JsonPropertyName("awslogs")] LogsData? Logs = null);
internal sealed record LogsData([property: JsonPropertyName("data")] string Data);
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
