using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Omny.Core.Events;
using Omny.Core.Events.Postgres;
using Omny.Core.Events.Sql;
using Omny.Core.Tenancy;

namespace Omny.Core.AspNet;

internal sealed class LocalEvents(PostgresEvents events, IServiceProvider services, OmnyEventHandlers handlers) : IEventTransport
{
    public ValueTask SendAsync(EventEnvelope envelope, CancellationToken cancellationToken) =>
        events.ConsumeAsync(envelope, Guid.NewGuid().ToString("D"), "default",
            session => handlers(services, session), cancellationToken);
}

internal sealed class LocalOutboxPump(PostgresEvents events, IEventTransport transport, Tenant[] databases,
    LocalSqsOutboxQueue? queue, ILogger<LocalOutboxPump> logger) : BackgroundService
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
