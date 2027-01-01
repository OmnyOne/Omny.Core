using System.Diagnostics;
using Omny.Core.Sql;
using Omny.Core.Tenancy;

namespace Omny.Core.Events.Sql;

public interface IEventTransport
{
    ValueTask SendAsync(EventEnvelope envelope, CancellationToken cancellationToken);
}

public enum OutboxFlushState { Drained, Pending, SendFailed }

public readonly record struct OutboxFlushResult(int Published, OutboxFlushState State);

public interface IOutboxStatements
{
    SqlStatement Enqueue(EventEnvelope envelope);
    SqlStatement EnqueueAll(IReadOnlyList<EventEnvelope> envelopes);
    SqlStatement Claim(string? sourceId);
    SqlStatement MarkFailed(Guid id);
    SqlStatement MarkSent(Guid id);
    SqlStatement Pending(string sourceId);
    SqlStatement PendingSources(string[] sourceIds);
    SqlStatement Accept(string consumer, Guid id);
}

public class SqlEvents(ITransactionalSql sql, IOutboxStatements statements)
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
    public async ValueTask EnqueueAsync(ISql session, Tenant tenant, EventEnvelope envelope,
        CancellationToken cancellationToken)
    {
        if (envelope.TenantId != tenant.Id)
            throw new InvalidOperationException("The outbox event belongs to another tenant.");

        await session.ExecuteAsync(tenant, statements.Enqueue(envelope), cancellationToken);
    }

    /// <summary>Enqueues many events with few statements.</summary>
    public async ValueTask EnqueueAsync(ISql session, Tenant tenant, IReadOnlyList<EventEnvelope> envelopes,
        CancellationToken cancellationToken)
    {
        if (envelopes.Any(envelope => envelope.TenantId != tenant.Id))
            throw new InvalidOperationException("An outbox event belongs to another tenant.");

        foreach (var chunk in envelopes.Chunk(SqlOutboxStatements.EventsPerStatement))
            await session.ExecuteAsync(tenant, statements.EnqueueAll(chunk), cancellationToken);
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
                var statement = statements.Claim(sourceId);

                var rows = await session.QueryAsync(database, statement, row => row.GetString(0), token);
                if (rows.Count == 0)
                    return;

                var envelope = DurableEvents.Deserialize(rows[0]);
                var parent = ActivityContext.TryParse(envelope.TraceParent, envelope.TraceState, true, out var context)
                    ? context : default;
                using var activity = DurableEvents.Tracing.StartActivity("outbox send", ActivityKind.Producer, parent);
                activity?.SetTag("messaging.message.id", envelope.Id.ToString());
                activity?.SetTag("omny.event.type", envelope.Type);
                try
                {
                    await transport.SendAsync(envelope, token);
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    activity?.SetStatus(ActivityStatusCode.Error, error.GetType().Name);
                    sendFailed = true;
                    // Keep the row pending and move it behind previously unattempted rows.
                    await session.ExecuteAsync(database, statements.MarkFailed(envelope.Id), token);
                    return;
                }

                await session.ExecuteAsync(database, statements.MarkSent(envelope.Id), token);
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
        var pending = await sql.QueryAsync(database, statements.Pending(sourceId), row => row.GetString(0), cancellationToken);
        return new(published, pending.Count == 0 ? OutboxFlushState.Drained : OutboxFlushState.Pending);
    }

    public ValueTask<IReadOnlyList<string>> FindPendingSourcesAsync(Tenant database, string[] sourceIds,
        CancellationToken cancellationToken = default) =>
        sql.QueryAsync(database, statements.PendingSources(sourceIds), row => row.GetString(0), cancellationToken);

    public ValueTask ConsumeAsync(EventEnvelope envelope, string invocationId, string consumer,
        Func<ISql, DurableEventHandlers> handlers, CancellationToken cancellationToken = default,
        bool lastAttempt = false)
    {
        var tenant = new Tenant(envelope.TenantId);
        return sql.InTransactionAsync(tenant, async (session, token) =>
        {
            using var remembered = RequestCache.Begin();
            var accepted = await session.ExecuteAsync(tenant, statements.Accept(consumer, envelope.Id), token);
            if (accepted == 0)
                return;

            var parent = ActivityContext.TryParse(envelope.TraceParent, envelope.TraceState, true, out var context)
                ? context : default;
            using var activity = DurableEvents.Tracing.StartActivity("event handle", ActivityKind.Consumer, parent);
            activity?.SetTag("messaging.message.id", envelope.Id.ToString());
            activity?.SetTag("omny.event.type", envelope.Type);
            await handlers(session).DispatchAsync(new(envelope, invocationId, lastAttempt), token);
        }, cancellationToken);
    }
}

/// <summary>Common outbox SQL. Providers supply a claim query with transaction-safe concurrency semantics.</summary>
public abstract class SqlOutboxStatements : IOutboxStatements
{
    public virtual SqlStatement Enqueue(EventEnvelope envelope) => new(
        "INSERT INTO omny_outbox(id, source_id, body) VALUES (@id, @source, @body)",
        new("id", envelope.Id), new("source", envelope.SourceId), new("body", DurableEvents.Serialize(envelope)));

    public const int EventsPerStatement = 500;

    public virtual SqlStatement EnqueueAll(IReadOnlyList<EventEnvelope> envelopes) => new(
        "INSERT INTO omny_outbox(id, source_id, body) VALUES "
            + string.Join(", ", envelopes.Select((_, index) => $"(@id{index}, @source{index}, @body{index})")),
        envelopes.SelectMany((envelope, index) => new SqlParameter[]
        {
            new("id" + index, envelope.Id), new("source" + index, envelope.SourceId),
            new("body" + index, DurableEvents.Serialize(envelope))
        }).ToArray());

    public abstract SqlStatement Claim(string? sourceId);

    public virtual SqlStatement MarkFailed(Guid id) => new(
        "UPDATE omny_outbox SET last_attempt_at = CURRENT_TIMESTAMP, attempts = attempts + 1 WHERE id = @id",
        new SqlParameter("id", id));

    public virtual SqlStatement MarkSent(Guid id) => new(
        "UPDATE omny_outbox SET sent_at = CURRENT_TIMESTAMP, last_attempt_at = CURRENT_TIMESTAMP, attempts = attempts + 1 WHERE id = @id",
        new SqlParameter("id", id));

    public virtual SqlStatement Pending(string sourceId) => new(
        "SELECT source_id FROM omny_outbox WHERE source_id = @source AND sent_at IS NULL LIMIT 1",
        new SqlParameter("source", sourceId));

    public virtual SqlStatement PendingSources(string[] sourceIds)
    {
        if (sourceIds.Length == 0)
            return new("SELECT source_id FROM omny_outbox WHERE 1 = 0");
        var parameters = sourceIds.Select((value, index) => new SqlParameter("source" + index, value)).ToArray();
        var placeholders = string.Join(", ", parameters.Select(parameter => "@" + parameter.Name));
        return new("SELECT DISTINCT source_id FROM omny_outbox WHERE sent_at IS NULL AND source_id IN (" + placeholders + ")", parameters);
    }

    public virtual SqlStatement Accept(string consumer, Guid id) => new(
        "INSERT INTO omny_inbox(consumer, event_id) VALUES (@consumer, @id) ON CONFLICT DO NOTHING",
        new("consumer", consumer), new("id", id));
}
