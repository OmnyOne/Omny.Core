using Amazon.DynamoDBv2;
using Microsoft.Extensions.Logging.Abstractions;
using Omny.Core.Caching.DynamoDb;
using Omny.Core.Events.Sql;
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Amazon.Lambda.Core;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using Omny.Core.Events;
using Omny.Core.Events.Lambda;
using Omny.Core.Events.Postgres;
using Omny.Core.Events.Sqs;
using Omny.Core.Sql;
using Omny.Core.Sql.Dapper;
using Omny.Core.Tenancy;
using Omny.Sample.Api;

var database = Environment.GetEnvironmentVariable("OMNY_DATABASE")
    ?? throw new InvalidOperationException("Set OMNY_DATABASE to a migrated test database.");
var sql = new PostgresSql(new TenantDatabases(database));
var tenantConfiguration = new PostgresTenantConfiguration(sql);
var events = new PostgresEvents(sql);
var statements = new VisitStatements();
var tenant = new Tenant(Guid.NewGuid().ToString("N"));
var visit = new VisitRecorded(tenant, Guid.NewGuid().ToString("N"), "Outbox test");
var source = Guid.NewGuid().ToString("N");
EventEnvelope envelope;
using (new Activity("root request").SetIdFormat(ActivityIdFormat.W3C).Start())
    envelope = VisitEvents.CreateEnvelope(visit, source, new EventUserContext("https://issuer.test", "alice"));
var restored = DurableEvents.Deserialize(DurableEvents.Serialize(envelope));
Check(restored.RootTraceId == envelope.RootTraceId && restored.UserContext == envelope.UserContext,
    "Event user context and root trace ID did not survive serialization.");

try
{
    await events.CommitAsync(tenant, envelope, async (session, token) =>
    {
        await session.ExecuteAsync(tenant, statements.Insert(visit), token);
        throw new ExpectedFailure();
    });
    throw new InvalidOperationException("Expected the transaction to fail.");
}
catch (ExpectedFailure)
{
    var visits = await sql.QueryAsync(tenant, statements.List(tenant.Id), row => row.GetString(0), default);
    Check(visits.Count == 0, "The visit write survived a rollback.");
    Check(await CountAsync("SELECT count(*) FROM omny_outbox WHERE id = @id") == 0, "The event survived a rollback.");
}
Console.WriteLine("PASS atomic rollback");

var statementSpans = new List<Activity>();
using (var listener = new ActivityListener
{
    ShouldListenTo = candidate => candidate.Name == SqlTracing.ActivitySourceName,
    Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
    ActivityStopped = statementSpans.Add
})
{
    ActivitySource.AddActivityListener(listener);
    async Task ReadAsync(params int[] values) => await sql.QueryAsync(tenant, new SqlStatement(
        "SELECT value::bigint FROM unnest(@values) AS value", new SqlParameter("values", values)), row => row.GetInt64(0), default);
    await ReadAsync(1);
    Check(statementSpans.Count == 0, "A statement outside a trace started its own.");
    using (var request = new Activity("request").SetIdFormat(ActivityIdFormat.W3C).Start())
    {
        await ReadAsync(40417, 2);
        await ReadAsync(40417, 2);
        await ReadAsync(2, 40417);
        Check(statementSpans.Count == 3 && statementSpans.All(span => span.ParentSpanId == request.SpanId
            && span.Kind == ActivityKind.Client && span.GetTagItem("db.response.returned_rows") is 2),
            "Statements were not traced under their request.");
    }
    var hashes = statementSpans.Select(span => (string)span.GetTagItem("omny.db.parameters_hash")!).ToArray();
    Check(hashes[0] == hashes[1] && hashes[1] != hashes[2], "The parameter hash does not identify repeated values.");
    Check(!statementSpans.SelectMany(span => span.TagObjects).Any(tag => tag.Value?.ToString()?.Contains("40417") == true),
        "A parameter value was exported.");
}
Console.WriteLine("PASS statement tracing");

var typedTable = "omny_sql_reader_test_" + Guid.NewGuid().ToString("N");
await sql.ExecuteAsync(tenant, new SqlStatement($"""
    CREATE TABLE {typedTable} (
        tenant_id text NOT NULL,
        record_id uuid NOT NULL,
        enabled boolean NOT NULL,
        PRIMARY KEY (tenant_id, record_id)
    )
    """), default);
try
{
    var typedId = Guid.NewGuid();
    await sql.ExecuteAsync(tenant, new SqlStatement($"""
        INSERT INTO {typedTable} (tenant_id, record_id, enabled) VALUES (@tenant_id, @record_id, @enabled)
        """, new("tenant_id", tenant.Id), new("record_id", typedId), new("enabled", true)), default);
    var typedRows = await sql.QueryAsync(tenant, new SqlStatement($"""
        SELECT record_id, enabled FROM {typedTable} WHERE tenant_id = @tenant_id AND record_id = @record_id
        """, new("tenant_id", tenant.Id), new("record_id", typedId)),
        row => (row.GetGuid(0), row.GetBoolean(1)), default);
    Check(typedRows.SequenceEqual([(typedId, true)]), "Typed UUID/boolean SQL round-trip changed values.");

    var rolledBackId = Guid.NewGuid();
    try
    {
        await sql.InTransactionAsync(tenant, async (session, token) =>
        {
            await session.ExecuteAsync(tenant, new SqlStatement($"""
                INSERT INTO {typedTable} (tenant_id, record_id, enabled) VALUES (@tenant_id, @record_id, @enabled)
                """, new("tenant_id", tenant.Id), new("record_id", rolledBackId), new("enabled", false)), token);
            throw new ExpectedFailure();
        });
        throw new InvalidOperationException("Expected the typed SQL transaction to fail.");
    }
    catch (ExpectedFailure)
    {
        var rolledBackRows = await sql.QueryAsync(tenant, new SqlStatement($"""
            SELECT record_id FROM {typedTable} WHERE tenant_id = @tenant_id AND record_id = @record_id
            """, new("tenant_id", tenant.Id), new("record_id", rolledBackId)), row => row.GetGuid(0), default);
        Check(rolledBackRows.Count == 0, "Typed row write survived transaction rollback.");
    }
    Console.WriteLine("PASS typed UUID/boolean SQL mapping and rollback");
}
finally
{
    await sql.ExecuteAsync(tenant, new SqlStatement($"DROP TABLE {typedTable}"), default);
}

await events.CommitAsync(tenant, envelope, async (session, token) =>
{
    await session.ExecuteAsync(tenant, statements.Insert(visit), token);
});
var transport = new RecordingTransport();
Check(await events.FlushAsync(tenant, transport, source) == new OutboxFlushResult(0, OutboxFlushState.SendFailed),
    "A failed delivery did not surface a retryable result.");
Check(await CountAsync("SELECT attempts::bigint FROM omny_outbox WHERE id = @id") == 1, "The failure was not recorded.");
Check(await events.DispatchAsync(tenant, transport, source) == 1, "Recovery did not send the pending event.");
Check(transport.Delivered == envelope.Id, "Recovery changed the event ID.");
Check(await CountAsync("SELECT count(*) FROM omny_outbox WHERE id = @id AND sent_at IS NOT NULL") == 1, "The successful delivery was not recorded.");
Check(await events.DispatchAsync(tenant, transport, source) == 0, "An already sent event was sent again.");
var consumed = DurableEvents.Deserialize(DurableEvents.Serialize(envelope));
await events.ConsumeAsync(consumed, "invocation-1", "default", session => VisitEvents.Register(session, statements));
await events.ConsumeAsync(consumed, "invocation-2", "default", session => VisitEvents.Register(session, statements));
var receipts = await sql.QueryAsync(tenant, statements.Receipt(tenant.Id, visit.Id), row => row.GetString(0), default);
Check(receipts.SequenceEqual([source]), "The delivery receipt was missing or showed the wrong source.");
Console.WriteLine("PASS delivery recovery, sent state, consumer deduplication and correlation");

var sessionStore = new PostgresBrowserSessions(sql);
var sessionScope = new SessionScope(tenant.Id, "cleanup.example.test");
var expiredHash = new string('a', 32) + Guid.NewGuid().ToString("N");
var liveHash = new string('b', 32) + Guid.NewGuid().ToString("N");
var sessionSubject = new TenantSubject("https://issuer.example.test", "cleanup-user");
await sessionStore.CreateAsync(sessionScope, expiredHash, sessionSubject, default);
await sessionStore.CreateAsync(sessionScope, liveHash, sessionSubject, default);
await sql.ExecuteAsync(tenant, new SqlStatement("""
    UPDATE omny_auth_sessions SET idle_expires_at = now() - interval '1 second' WHERE token_hash = @hash
    """, new SqlParameter("hash", expiredHash)), default);
Check(await sessionStore.CleanupExpiredAsync(1) == 1, "Cleanup did not remove one expired session.");
Check(await sessionStore.FindAsync(sessionScope, liveHash, default) == sessionSubject, "Cleanup removed a live session.");
Check(await sessionStore.CleanupExpiredAsync(1) == 0, "Cleanup did not drain the expired batch.");
await sessionStore.RemoveAsync(sessionScope, liveHash, default);
Console.WriteLine("PASS bounded expired session cleanup");

Check((await events.FindPendingSourcesAsync(tenant, [])).Count == 0, "Empty source selection should return no events.");
Check((await events.FindPendingSourcesAsync(tenant, ["quoted' source"])).Count == 0,
    "Source selection should treat values as parameters.");

var roleSubject = new TenantSubject("https://issuer.example.test", "role-management-test");
await tenantConfiguration.AssignRoleAsync(tenant, roleSubject, "staff", default);
await tenantConfiguration.AssignRoleAsync(tenant, roleSubject, "staff", default);
var assignedRoles = await tenantConfiguration.FindRolesAsync(tenant, roleSubject, default);
Check(assignedRoles is { Count: 1 } && assignedRoles.Contains("staff"),
    "Role assignment was not persisted exactly once.");
Check((await tenantConfiguration.FindSubjectsAsync(tenant, ["admin", "staff"], default)).SequenceEqual([roleSubject])
    && (await tenantConfiguration.FindSubjectsAsync(tenant, ["admin"], default)).Count == 0
    && (await tenantConfiguration.FindSubjectsAsync(tenant, [], default)).Count == 0,
    "Role holders did not match the persisted grants.");
await tenantConfiguration.RemoveRoleAsync(tenant, roleSubject, "staff", default);
var removedRoles = await tenantConfiguration.FindRolesAsync(tenant, roleSubject, default);
Check(removedRoles is { Count: 0 }, "Role removal did not remove the persisted grant.");
Console.WriteLine("PASS tenant role assignment mutation and idempotency");

var invocation = Guid.NewGuid().ToString("D");
var otherInvocation = Guid.NewGuid().ToString("D");
var followUp = envelope with { Id = Guid.NewGuid(), SourceId = invocation };
var secondFollowUp = envelope with { Id = Guid.NewGuid(), SourceId = invocation };
var unrelated = envelope with { Id = Guid.NewGuid(), SourceId = otherInvocation };
var triggeringVisit = visit with { Id = Guid.NewGuid().ToString("N") };
await sql.ExecuteAsync(tenant, statements.Insert(triggeringVisit), default);
var triggering = VisitEvents.CreateEnvelope(triggeringVisit, source);

await events.ConsumeAsync(triggering, invocation, "follow-up-test", session =>
{
    var handlers = VisitEvents.Register(session, statements);
    return OutboxFollowUps.Register(handlers, session, followUp, secondFollowUp);
});
await events.CommitAsync(tenant, unrelated, (_, _) => ValueTask.CompletedTask);
var targeted = new RecordingTransport();
Check(await events.FlushAsync(tenant, targeted, invocation) == new OutboxFlushResult(0, OutboxFlushState.SendFailed),
    "A follow-up publish failure was not reported.");
Check(await events.FlushAsync(tenant, targeted, invocation, limit: 1) == new OutboxFlushResult(1, OutboxFlushState.Pending),
    "The scoped flush did not report the committed follow-up left by its limit.");
Check(await events.FlushAsync(tenant, targeted, invocation, limit: 1) == new OutboxFlushResult(1, OutboxFlushState.Drained),
    "The second scoped flush did not finish the invocation.");
Check((await events.FindPendingSourcesAsync(tenant, [invocation, otherInvocation])).SequenceEqual([otherInvocation]),
    "The recovery lookup included a drained invocation or omitted a pending one.");
Check(await events.FlushAsync(tenant, targeted, otherInvocation) == new OutboxFlushResult(1, OutboxFlushState.Drained),
    "Recovery touched another invocation.");
Check(targeted.Delivered == unrelated.Id, "The unrelated event was not preserved for its own recovery.");
Console.WriteLine("PASS follow-up event flush, pending-state reporting, and invocation isolation");

var runtimeTimeout = Guid.NewGuid().ToString("D");
var runtimeError = Guid.NewGuid().ToString("D");
var healthy = Guid.NewGuid().ToString("D");
var logBatch = new
{
    messageType = "DATA_MESSAGE",
    logEvents = new[]
    {
        new { message = $"[WARNING] {LambdaOutboxRecovery.Message(invocation, "send_failed")}" },
        new { message = LambdaOutboxRecovery.Message(invocation, "pending") },
        new { message = $"REPORT RequestId: {runtimeTimeout}\tDuration: 3000.0 ms\tStatus: timeout" },
        new { message = $"REPORT RequestId: {runtimeError}\tStatus: error\tError Type: Runtime.ExitError" },
        new { message = $"REPORT RequestId: {healthy}\tDuration: 1.0 ms" },
        new { message = LambdaOutboxRecovery.Message("not-an-id", "pending") }
    }
};
var parsed = await LambdaOutboxRecovery.ReadSourceIdsAsync(Compress(JsonSerializer.SerializeToUtf8Bytes(logBatch)), default);
Check(parsed.ToHashSet().SetEquals([invocation, runtimeTimeout, runtimeError]), "Recovery sources were not parsed or deduplicated.");
Check((await LambdaOutboxRecovery.ReadSourceIdsAsync(Compress("""{"messageType":"CONTROL_MESSAGE"}"""u8.ToArray()), default)).Count == 0,
    "A CloudWatch delivery probe triggered recovery.");
Console.WriteLine("PASS CloudWatch failure signals, deduplication, and subscription probe handling");

var lambdaVisit = visit with { Id = Guid.NewGuid().ToString("N") };
await sql.ExecuteAsync(tenant, statements.Insert(lambdaVisit), default);
var lambdaEvent = VisitEvents.CreateEnvelope(lambdaVisit, source);
var lambdaFollowUp = envelope with { Id = Guid.NewGuid() };
var lambdaTransport = new CollectingTransport();
var lambdaContext = new TestLambdaContext();
var consumer = new LambdaEvents(events, lambdaTransport, [tenant],
    session => OutboxFollowUps.Register(VisitEvents.Register(session, statements), session, lambdaFollowUp), "lambda-test");
var batch = await consumer.HandleAsync(new([new("good", DurableEvents.Serialize(lambdaEvent)), new("bad", "not json")]), lambdaContext);
Check(batch.BatchItemFailures.Select(failure => failure.ItemIdentifier).SequenceEqual(["bad"]),
    "The event batch did not report only its failed message for redelivery.");
Check(lambdaTransport.Sent.SequenceEqual([lambdaFollowUp.Id]), "The event batch did not send its committed follow-up.");
Check(lambdaContext.Lines.Any(line => line.Contains(LambdaOutboxRecovery.Message(lambdaContext.AwsRequestId, "handler_failed"))),
    "A failed event did not raise the recovery signal.");
batch = await consumer.HandleAsync(new([new("again", DurableEvents.Serialize(lambdaEvent))]), lambdaContext);
Check(batch.BatchItemFailures.Length == 0 && lambdaTransport.Sent.Count == 1, "A redelivered event was handled twice.");

var strandedSource = Guid.NewGuid().ToString("D");
var stranded = envelope with { Id = Guid.NewGuid(), SourceId = strandedSource };
await events.CommitAsync(tenant, stranded, (_, _) => ValueTask.CompletedTask);
var recovery = new LambdaEvents(events, lambdaTransport, [tenant],
    session => VisitEvents.Register(session, statements), LambdaEvents.RecoveryConsumer);
await recovery.HandleAsync(new(Logs: new(Compress(JsonSerializer.SerializeToUtf8Bytes(new
{
    messageType = "DATA_MESSAGE",
    logEvents = new[] { new { message = LambdaOutboxRecovery.Message(strandedSource, "send_failed") } }
})))), lambdaContext);
Check(lambdaTransport.Sent.Contains(stranded.Id), "Log-driven recovery did not send the stranded event.");
await recovery.HandleAsync(new(Recover: true), lambdaContext);
var sweepLines = lambdaContext.Lines.Count;
await recovery.HandleAsync(new(Recover: true), lambdaContext);
Check(lambdaContext.Lines.Count == sweepLines, "A sweep that found nothing raised an alert.");
var missed = Enumerable.Range(0, 23).Select(_ => envelope with { Id = Guid.NewGuid(), SourceId = Guid.NewGuid().ToString("D") }).ToArray();
foreach (var item in missed)
    await events.CommitAsync(tenant, item, (_, _) => ValueTask.CompletedTask);
await recovery.HandleAsync(new(Recover: true), lambdaContext);
Check(missed.All(item => lambdaTransport.Sent.Contains(item.Id)), "The sweep did not send every pending event.");
Check(lambdaContext.Lines.Last().Contains($"{LambdaEvents.SweepRecoveredSignal} count=23"), "The sweep did not report what it recovered.");
Console.WriteLine("PASS Lambda event batches, partial failures, follow-ups, and outbox recovery");

var outboxBatch = Enumerable.Range(0, SqlOutboxStatements.EventsPerStatement + 1)
    .Select(_ => envelope with { Id = Guid.NewGuid(), SourceId = "batch-" + tenant.Id }).ToArray();
await sql.InTransactionAsync(tenant, (session, token) => PostgresEvents.EnqueueAsync(session, tenant, outboxBatch, token), default);
var enqueued = await sql.QueryAsync(tenant, new SqlStatement("SELECT count(*) FROM omny_outbox WHERE source_id = @source",
    new SqlParameter("source", "batch-" + tenant.Id)), row => row.GetInt64(0), default);
Check(enqueued.Single() == outboxBatch.Length, "The batch enqueue did not write every event.");
await sql.ExecuteAsync(tenant, new SqlStatement("DELETE FROM omny_outbox WHERE source_id = @source",
    new SqlParameter("source", "batch-" + tenant.Id)), default);
Console.WriteLine("PASS batch outbox enqueue");

await MessagingChecks.RunAsync(database, sql, events);
Console.WriteLine("PASS groups, broadcast audiences, delivery, and recipient history");

if (Environment.GetEnvironmentVariable("OMNY_TEST_SQS_ENDPOINT") is { } endpoint)
{
    using var dynamo = new AmazonDynamoDBClient(new BasicAWSCredentials("test", "test"),
        new AmazonDynamoDBConfig { ServiceURL = endpoint, AuthenticationRegion = "us-east-1" });
    var table = "omny-cache-" + tenant.Id;
    await DynamoDbTenantCacheStore.CreateTableAsync(dynamo, table, default);
    await DynamoDbTenantCacheStore.CreateTableAsync(dynamo, table, default);
    var cache = new DynamoDbTenantCacheStore(dynamo, table, NullLogger.Instance);
    var empty = (await cache.ReadAsync("key", default))!.Value;
    Check(empty is { Value: null, Version: null }, "An unknown key had an entry.");
    await cache.FillAsync("key", "first", empty.Version, TimeSpan.FromMinutes(1), default);
    var filled = (await cache.ReadAsync("key", default))!.Value;
    Check(filled.Value == "first", "The value was not cached.");
    await cache.InvalidateAsync("key", default);
    await cache.FillAsync("key", "stale", filled.Version, TimeSpan.FromMinutes(1), default);
    var invalidated = (await cache.ReadAsync("key", default))!.Value;
    Check(invalidated.Value is null, "A fill that read before the invalidation was accepted.");
    await cache.FillAsync("key", "expired", invalidated.Version, TimeSpan.FromSeconds(-1), default);
    Check((await cache.ReadAsync("key", default))!.Value.Value is null, "An expired value was returned.");
    var missing = new DynamoDbTenantCacheStore(dynamo, table + "-missing", NullLogger.Instance);
    Check(await missing.ReadAsync("key", default) is null, "A failed read did not fall back to the source.");
    await dynamo.DeleteTableAsync(table);
    Console.WriteLine("PASS DynamoDB tenant cache");

    using var sqs = new AmazonSQSClient(new BasicAWSCredentials("test", "test"),
        new AmazonSQSConfig { ServiceURL = endpoint, AuthenticationRegion = "us-east-1" });
    var general = (await sqs.CreateQueueAsync($"omny-default-{tenant.Id}")).QueueUrl;
    var specific = (await sqs.CreateQueueAsync($"omny-receipts-{tenant.Id}")).QueueUrl;
    try
    {
        var sender = new SqsEvents(sqs, general, new Dictionary<string, string> { [envelope.Type] = specific });
        await sender.SendAsync(envelope, default);
        var unmapped = envelope with { Id = Guid.NewGuid(), Type = "unmapped.v1" };
        await sender.SendAsync(unmapped, default);
        Check(await ReceiveAsync(specific) == envelope.Id, "The mapped event did not arrive on its configured queue.");
        Check(await ReceiveAsync(general) == unmapped.Id, "The unmapped event did not arrive on the default queue.");
        Console.WriteLine("PASS SQS-specific and default queue routing");
    }
    finally
    {
        await sqs.DeleteQueueAsync(specific);
        await sqs.DeleteQueueAsync(general);
    }

    async Task<Guid> ReceiveAsync(string queue)
    {
        var batch = await sqs.ReceiveMessageAsync(new ReceiveMessageRequest { QueueUrl = queue, WaitTimeSeconds = 5 });
        return DurableEvents.Deserialize(batch.Messages.Single().Body).Id;
    }
}

async ValueTask<long> CountAsync(string statement)
{
    var counts = await sql.QueryAsync(tenant, new SqlStatement(statement, new SqlParameter("id", envelope.Id)),
        row => row.GetInt64(0), default);
    return counts.Single();
}

static string Compress(byte[] payload)
{
    using var compressed = new MemoryStream();
    using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        gzip.Write(payload);
    return Convert.ToBase64String(compressed.ToArray());
}

static void Check(bool condition, string failure)
{
    if (!condition)
        throw new InvalidOperationException(failure);
}

internal static class OutboxFollowUps
{
    public static DurableEventHandlers Register(DurableEventHandlers handlers, ISql session, params EventEnvelope[] followUps)
    {
        handlers.Subscribe<VisitRecorded>(VisitRecordedOmnyEvent.Name, async (visit, delivery, token) =>
        {
            foreach (var next in followUps)
                await PostgresEvents.EnqueueAsync(session, visit.Tenant, next with { SourceId = delivery.InvocationId }, token);
        });
        return handlers;
    }
}

internal sealed class ExpectedFailure : Exception;

internal sealed class RecordingTransport : IEventTransport
{
    private bool failed;
    public Guid? Delivered { get; private set; }

    public ValueTask SendAsync(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        if (!failed)
        {
            failed = true;
            throw new IOException("Injected delivery failure.");
        }

        Delivered = envelope.Id;
        return ValueTask.CompletedTask;
    }
}

internal sealed class CollectingTransport : IEventTransport
{
    public List<Guid> Sent { get; } = [];

    public ValueTask SendAsync(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        Sent.Add(envelope.Id);
        return ValueTask.CompletedTask;
    }
}

internal sealed class TestLambdaContext : ILambdaContext, ILambdaLogger
{
    public List<string> Lines { get; } = [];
    public string AwsRequestId { get; } = Guid.NewGuid().ToString("D");
    public IClientContext ClientContext => null!;
    public string FunctionName => "test";
    public string FunctionVersion => "1";
    public ICognitoIdentity Identity => null!;
    public string InvokedFunctionArn => "";
    public ILambdaLogger Logger => this;
    public string LogGroupName => "";
    public string LogStreamName => "";
    public int MemoryLimitInMB => 256;
    public TimeSpan RemainingTime => TimeSpan.FromSeconds(30);
    public void Log(string message) => Lines.Add(message);
    public void LogLine(string message) => Lines.Add(message);
    public void Log(string level, string message) => Lines.Add(message);
}
