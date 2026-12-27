using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using Omny.Core.Events;
using Omny.Core.Events.Postgres;
using Omny.Core.Events.Sqs;
using Omny.Core.Sql;
using Omny.Core.Sql.Dapper;
using Omny.Core.Tenancy;
using Omny.Sample.Api;

var database = Environment.GetEnvironmentVariable("OMNY_DATABASE")
    ?? throw new InvalidOperationException("Set OMNY_DATABASE to a migrated test database.");
var sql = new PostgresSql(new TenantDatabases(database));
var events = new PostgresEvents(sql);
var statements = new VisitStatements();
var tenant = new Tenant(Guid.NewGuid().ToString("N"));
var visit = new VisitRecorded(tenant, Guid.NewGuid().ToString("N"), "Outbox test");
var source = Guid.NewGuid().ToString("N");
var envelope = VisitEvents.CreateEnvelope(visit, source);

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

await events.CommitAsync(tenant, envelope, async (session, token) =>
{
    await session.ExecuteAsync(tenant, statements.Insert(visit), token);
});
var transport = new RecordingTransport();
Check(await events.DispatchAsync(tenant, transport, source) == 0, "A failed delivery was marked sent.");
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

if (Environment.GetEnvironmentVariable("OMNY_TEST_SQS_ENDPOINT") is { } endpoint)
{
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

static void Check(bool condition, string failure)
{
    if (!condition)
        throw new InvalidOperationException(failure);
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
