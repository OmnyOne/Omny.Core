using System.Diagnostics;
using Omny.Core.Sql;
using Omny.Core.Tenancy;

namespace Omny.Core.Events.Postgres;

public interface IEventTransport
{
    ValueTask SendAsync(EventEnvelope envelope, CancellationToken cancellationToken);
}

public enum OutboxFlushState { Drained, Pending, SendFailed }

public readonly record struct OutboxFlushResult(int Published, OutboxFlushState State);

public sealed class PostgresEvents(ITransactionalSql sql)
{
    public ValueTask CommitAsync(Tenant tenant, EventEnvelope envelope, Func<ISql, CancellationToken, ValueTask> change,
        CancellationToken cancellationToken = default) =>
        sql.InTransactionAsync(tenant, async (session, token) =>
        {
            if (envelope.TenantId != tenant.Id)
                throw new InvalidOperationException("The outbox event belongs to another tenant.");

            await change(session, token);
            await EnqueueAsync(session, tenant, envelope, token);
        }, cancellationToken);

    // An event handler can enqueue a follow-up using the same session as its inbox and business writes.
    public static async ValueTask EnqueueAsync(ISql session, Tenant tenant, EventEnvelope envelope,
        CancellationToken cancellationToken)
    {
        if (envelope.TenantId != tenant.Id)
            throw new InvalidOperationException("The outbox event belongs to another tenant.");

        await session.ExecuteAsync(tenant, new("""
            INSERT INTO omny_outbox(id, source_id, body) VALUES (@id, @source, @body)
            """, new("id", envelope.Id), new("source", envelope.SourceId), new("body", DurableEvents.Serialize(envelope))),
            cancellationToken);
    }

    public async ValueTask<int> DispatchAsync(Tenant database, IEventTransport transport, string? sourceId = null,
        int limit = 10, CancellationToken cancellationToken = default) =>
        (await FlushAsync(database, transport, sourceId, limit, cancellationToken)).Published;

    public async ValueTask<OutboxFlushResult> FlushAsync(Tenant database, IEventTransport transport,
        string? sourceId = null, int limit = 10, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(limit));
        var published = 0;

        // Use one transaction per message so a later delivery failure preserves earlier successful updates.
        for (; published < limit; published++)
        {
            var delivered = false;
            var sendFailed = false;
            await sql.InTransactionAsync(database, async (session, token) =>
            {
                var statement = sourceId is null
                    ? new SqlStatement("""
                        SELECT body FROM omny_outbox WHERE sent_at IS NULL
                        ORDER BY last_attempt_at NULLS FIRST, created_at FOR UPDATE SKIP LOCKED LIMIT 1
                        """)
                    : new SqlStatement("""
                        SELECT body FROM omny_outbox WHERE sent_at IS NULL AND source_id = @source
                        ORDER BY created_at FOR UPDATE SKIP LOCKED LIMIT 1
                        """, new SqlParameter("source", sourceId));

                var rows = await session.QueryAsync(database, statement, row => row.GetString(0), token);
                if (rows.Count == 0)
                    return;

                var envelope = DurableEvents.Deserialize(rows[0]);
                var parent = ActivityContext.TryParse(envelope.TraceParent, envelope.TraceState, true, out var context)
                    ? context : default;
                using var activity = DurableEvents.Tracing.StartActivity("outbox send", ActivityKind.Producer, parent);
                activity?.SetTag("messaging.message.id", envelope.Id.ToString());
                try
                {
                    await transport.SendAsync(envelope, token);
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    activity?.SetStatus(ActivityStatusCode.Error, error.GetType().Name);
                    sendFailed = true;
                    // Keep the row pending and move it behind previously unattempted rows.
                    await session.ExecuteAsync(database, new("""
                        UPDATE omny_outbox SET last_attempt_at = now(), attempts = attempts + 1 WHERE id = @id
                        """, new SqlParameter("id", envelope.Id)), token);
                    return;
                }

                await session.ExecuteAsync(database, new("""
                    UPDATE omny_outbox SET sent_at = now(), last_attempt_at = now(), attempts = attempts + 1
                    WHERE id = @id
                    """, new SqlParameter("id", envelope.Id)), token);
                delivered = true;
            }, cancellationToken);
            if (sendFailed)
                return new(published, OutboxFlushState.SendFailed);
            if (!delivered)
                break;
        }

        if (sourceId is null)
            return new(published, published == limit ? OutboxFlushState.Pending : OutboxFlushState.Drained);

        // A competing dispatcher may hold a lock, or this invocation may have exhausted its batch.
        var pending = await sql.QueryAsync(database, new("""
            SELECT 1::bigint FROM omny_outbox WHERE source_id = @source AND sent_at IS NULL LIMIT 1
            """, new SqlParameter("source", sourceId)), row => row.GetInt64(0), cancellationToken);
        return new(published, pending.Count == 0 ? OutboxFlushState.Drained : OutboxFlushState.Pending);
    }

    public ValueTask<IReadOnlyList<string>> FindPendingSourcesAsync(Tenant database, string[] sourceIds,
        CancellationToken cancellationToken = default) =>
        sql.QueryAsync(database, new("""
            SELECT DISTINCT source_id FROM omny_outbox WHERE sent_at IS NULL AND source_id = ANY(@sources)
            """, new SqlParameter("sources", sourceIds)), row => row.GetString(0), cancellationToken);

    public ValueTask ConsumeAsync(EventEnvelope envelope, string invocationId, string consumer,
        Func<ISql, DurableEventHandlers> handlers, CancellationToken cancellationToken = default)
    {
        var tenant = new Tenant(envelope.TenantId);
        return sql.InTransactionAsync(tenant, async (session, token) =>
        {
            var accepted = await session.ExecuteAsync(tenant, new("""
                INSERT INTO omny_inbox(consumer, event_id) VALUES (@consumer, @id)
                ON CONFLICT DO NOTHING
                """, new("consumer", consumer), new("id", envelope.Id)), token);
            if (accepted == 0)
                return;

            var parent = ActivityContext.TryParse(envelope.TraceParent, envelope.TraceState, true, out var context)
                ? context : default;
            using var activity = DurableEvents.Tracing.StartActivity("event handle", ActivityKind.Consumer, parent);
            activity?.SetTag("messaging.message.id", envelope.Id.ToString());
            await handlers(session).DispatchAsync(new(envelope, invocationId), token);
        }, cancellationToken);
    }
}
