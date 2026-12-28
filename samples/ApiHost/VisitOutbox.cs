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

internal sealed class LocalEvents(PostgresEvents events, IVisitStatements statements) : IEventTransport
{
    public ValueTask SendAsync(EventEnvelope envelope, CancellationToken cancellationToken) =>
        events.ConsumeAsync(envelope, Guid.NewGuid().ToString("D"), "default",
            session => VisitEvents.Register(session, statements), cancellationToken);
}

internal sealed class LocalOutboxPump(PostgresEvents events, IEventTransport transport, Tenant[] databases,
    FlociOutboxQueue? queue, ILogger<LocalOutboxPump> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var ticks = new PeriodicTimer(TimeSpan.FromMilliseconds(300));
        while (await ticks.WaitForNextTickAsync(stoppingToken))
        {
            if (queue is not null)
            {
                try
                {
                    await queue.EnsureCreatedAsync(stoppingToken);
                    await queue.ConsumePendingAsync(stoppingToken);
                }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(error, "Local SQS polling failed.");
                }
            }

            foreach (var database in databases)
            {
                try
                {
                    await events.DispatchAsync(database, transport, cancellationToken: stoppingToken);
                }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(error, "Outbox recovery failed for {Database}", database.Id);
                }
            }
        }
    }
}
