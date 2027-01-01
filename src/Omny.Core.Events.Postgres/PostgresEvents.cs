using Omny.Core.Events.Sql;
using Omny.Core.Sql;
using Omny.Core.Tenancy;

namespace Omny.Core.Events.Postgres;

public sealed class PostgresEvents(ITransactionalSql sql) : SqlEvents(sql, new PostgresOutboxStatements())
{
    public static new async ValueTask EnqueueAsync(ISql session, Tenant tenant, IReadOnlyList<EventEnvelope> envelopes,
        CancellationToken token)
    {
        if (envelopes.Any(envelope => envelope.TenantId != tenant.Id))
            throw new InvalidOperationException("An outbox event belongs to another tenant.");
        foreach (var chunk in envelopes.Chunk(SqlOutboxStatements.EventsPerStatement))
            await session.ExecuteAsync(tenant, new PostgresOutboxStatements().EnqueueAll(chunk), token);
    }

    public static new async ValueTask EnqueueAsync(ISql session, Tenant tenant, EventEnvelope envelope, CancellationToken token)
    {
        if (envelope.TenantId != tenant.Id)
            throw new InvalidOperationException("The outbox event belongs to another tenant.");
        await session.ExecuteAsync(tenant, new PostgresOutboxStatements().Enqueue(envelope), token);
    }
}

public sealed class PostgresOutboxStatements : SqlOutboxStatements
{
    public override SqlStatement Claim(string? sourceId) => sourceId is null
        ? new("SELECT body FROM omny_outbox WHERE sent_at IS NULL ORDER BY last_attempt_at NULLS FIRST, created_at FOR UPDATE SKIP LOCKED LIMIT 1")
        : new("SELECT body FROM omny_outbox WHERE sent_at IS NULL AND source_id = @source ORDER BY created_at FOR UPDATE SKIP LOCKED LIMIT 1", new SqlParameter("source", sourceId));
}
