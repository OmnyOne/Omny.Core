using Omny.Core.Events.Sql;
using Omny.Core.Events;
using Omny.Core.Events.Postgres;
using Omny.Core.Tenancy;
using Omny.Sample.Api;

internal sealed class PostgresVisitWriter(PostgresEvents events, IVisitStatements statements) : IVisitWriter
{
    public ValueTask RecordAsync(VisitRecorded visit, string sourceId, CancellationToken cancellationToken) =>
        events.CommitAsync(visit.Tenant, VisitEvents.CreateEnvelope(visit, sourceId), async (session, token) =>
        {
            await session.ExecuteAsync(visit.Tenant, statements.Insert(visit), token);
        }, cancellationToken);
}
