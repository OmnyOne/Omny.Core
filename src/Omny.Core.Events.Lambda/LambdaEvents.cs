using System.Diagnostics;
using System.Text.Json.Serialization;
using Amazon.Lambda.Core;
using Amazon.Lambda.RuntimeSupport;
using Amazon.Lambda.Serialization.SystemTextJson;
using Omny.Core.Events.Sql;
using Omny.Core.Events.Sqs;
using Omny.Core.Sql;
using Omny.Core.Tenancy;

namespace Omny.Core.Events.Lambda;

/// <summary>
/// Consumes SQS event batches, or recovers committed outbox messages, for one named Lambda consumer.
/// The same application binary can serve HTTP and events: start this loop when <see cref="ConsumerVariable"/> is set.
/// </summary>
/// <param name="databases">One tenant per distinct outbox database. Recovery visits every entry.</param>
public sealed class LambdaEvents(SqlEvents events, IEventTransport transport, IReadOnlyCollection<Tenant> databases,
    Func<ISql, DurableEventHandlers> handlers, string consumer,
    Func<string, IReadOnlyList<EventEnvelope>?>? readExternal = null)
{
    /// <summary>How many times the queue delivers a message before it moves to the dead-letter queue.</summary>
    public const string MaxAttemptsVariable = "OMNY_EVENT_MAX_ATTEMPTS";

    private readonly int? maxAttempts =
        int.TryParse(Environment.GetEnvironmentVariable(MaxAttemptsVariable), out var attempts) ? attempts : null;

    public const string ConsumerVariable = "OMNY_EVENT_CONSUMER";
    public const string RecoveryConsumer = "recovery";
    public const string SweepRecoveredSignal = "OMNY_OUTBOX_SWEEP_RECOVERED";

    public static string? ConfiguredConsumer =>
        Environment.GetEnvironmentVariable(ConsumerVariable) is { Length: > 0 } name ? name : null;

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        using var bootstrap = LambdaBootstrapBuilder.Create<LambdaEventInvocation, LambdaEventResult>(
            HandleAsync, new SourceGeneratorLambdaJsonSerializer<LambdaEventJson>()).Build();
        await bootstrap.RunAsync(cancellationToken);
    }

    public async Task<LambdaEventResult> HandleAsync(LambdaEventInvocation request, ILambdaContext context)
    {
        using var activity = DurableEvents.Tracing.StartActivity(
            consumer == RecoveryConsumer ? "outbox recovery" : "sqs batch", ActivityKind.Consumer);
        activity?.SetTag("faas.invocation_id", context.AwsRequestId);
        var margin = TimeSpan.FromMilliseconds(500);
        using var timeout = new CancellationTokenSource(
            context.RemainingTime > margin ? context.RemainingTime - margin : TimeSpan.Zero);
        if (consumer == RecoveryConsumer)
        {
            await RecoverAsync(request, context, timeout.Token);
            return new([]);
        }
        return await ConsumeAsync(request, context, timeout.Token);
    }

    private async Task RecoverAsync(LambdaEventInvocation request, ILambdaContext context, CancellationToken cancellationToken)
    {
        if (request.Logs is { Data.Length: > 0 } logs)
        {
            var sources = await LambdaOutboxRecovery.ReadSourceIdsAsync(logs.Data, cancellationToken);
            if (sources.Count == 0)
                return;

            var requested = sources.ToArray();
            var retry = false;
            foreach (var database in databases)
                foreach (var source in await events.FindPendingSourcesAsync(database, requested, cancellationToken))
                {
                    var result = await events.FlushAsync(database, transport, source, limit: 50,
                        cancellationToken: cancellationToken);
                    retry |= result.State != OutboxFlushState.Drained;
                }
            if (retry)
                throw new InvalidOperationException("Targeted outbox recovery left committed messages pending.");
            return;
        }

        if (!request.Recover)
            throw new InvalidOperationException("Expected a CloudWatch Logs subscription batch or scheduled recovery signal.");
        var recovered = 0;
        var failed = false;
        try
        {
            foreach (var database in databases)
            {
                OutboxFlushResult result;
                do
                {
                    // Small batches keep the count accurate when the invocation runs out of time.
                    result = await events.FlushAsync(database, transport, limit: 10, cancellationToken: cancellationToken);
                    recovered += result.Published;
                } while (result.State == OutboxFlushState.Pending);
                failed |= result.State == OutboxFlushState.SendFailed;
            }
        }
        finally
        {
            // A healthy system leaves nothing for the sweep, so deployments alert on this line.
            if (recovered > 0)
                context.Logger.LogWarning($"{SweepRecoveredSignal} count={recovered}");
        }
        if (failed)
            throw new InvalidOperationException("The outbox sweep could not send every pending message.");
    }

    private async Task<LambdaEventResult> ConsumeAsync(LambdaEventInvocation request, ILambdaContext context,
        CancellationToken cancellationToken)
    {
        if (request.Records is null)
            throw new InvalidOperationException("Expected an SQS event batch.");

        var failures = new List<LambdaBatchFailure>();
        var handledTenants = new HashSet<Tenant>();
        foreach (var message in request.Records)
        {
            try
            {
                // A queue can also carry messages from other services, which the host turns into events.
                var lastAttempt = int.TryParse(message.Attributes?.GetValueOrDefault("ApproximateReceiveCount"),
                    out var received) && received >= maxAttempts;
                foreach (var envelope in readExternal?.Invoke(message.Body) ?? [DurableEvents.Deserialize(message.Body)])
                {
                    handledTenants.Add(new Tenant(envelope.TenantId));
                    await events.ConsumeAsync(envelope, context.AwsRequestId, consumer, handlers, cancellationToken,
                        lastAttempt);
                }
            }
            catch (Exception error)
            {
                context.Logger.LogError($"OMNY_EVENT_HANDLER_FAILED source_id={context.AwsRequestId} message_id={message.MessageId} error_type={error.GetType().Name}");
                failures.Add(new(message.MessageId));
            }
        }

        // Follow-up events only leave now if their handler wrote them with this invocation as their source.
        var reason = failures.Count > 0 ? "handler_failed" : null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        foreach (var tenant in handledTenants)
        {
            try
            {
                var result = await events.FlushAsync(tenant, transport, context.AwsRequestId, limit: 100,
                    cancellationToken: deadline.Token);
                if (result.State != OutboxFlushState.Drained)
                    reason = result.State == OutboxFlushState.SendFailed ? "send_failed" : "pending";
            }
            catch (Exception error)
            {
                reason = "flush_interrupted";
                context.Logger.LogWarning($"Outbox flush interrupted for {context.AwsRequestId}: {error.GetType().Name}");
                if (deadline.IsCancellationRequested)
                    break;
            }
        }
        if (reason is not null)
            context.Logger.LogWarning(LambdaOutboxRecovery.Message(context.AwsRequestId, reason));
        return new(failures.ToArray());
    }
}

public sealed record LambdaEventInvocation(
    [property: JsonPropertyName("Records")] LambdaQueueMessage[]? Records = null,
    [property: JsonPropertyName("recover")] bool Recover = false,
    [property: JsonPropertyName("awslogs")] LambdaLogsData? Logs = null);
public sealed record LambdaLogsData([property: JsonPropertyName("data")] string Data);
public sealed record LambdaQueueMessage(
    [property: JsonPropertyName("messageId")] string MessageId,
    [property: JsonPropertyName("body")] string Body,
    [property: JsonPropertyName("attributes")] Dictionary<string, string>? Attributes = null);
public sealed record LambdaBatchFailure([property: JsonPropertyName("itemIdentifier")] string ItemIdentifier);
public sealed record LambdaEventResult(
    [property: JsonPropertyName("batchItemFailures")] LambdaBatchFailure[] BatchItemFailures);

[JsonSerializable(typeof(LambdaEventInvocation))]
[JsonSerializable(typeof(LambdaEventResult))]
internal partial class LambdaEventJson : JsonSerializerContext;
