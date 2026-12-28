using Omny.Core.Events.Sql;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using Omny.Core.Events;
using Omny.Core.Events.Postgres;
using Omny.Core.Events.Sqs;
using Omny.Sample.Api;

internal sealed class FlociOutboxQueue : IEventTransport, IDisposable
{
    private readonly AmazonSQSClient client;
    private readonly string queueName;
    private readonly PostgresEvents events;
    private readonly IVisitStatements statements;
    private volatile Queue? queue;

    public FlociOutboxQueue(IConfiguration configuration, string queueName, PostgresEvents events, IVisitStatements statements)
    {
        this.queueName = queueName;
        this.events = events;
        this.statements = statements;
        var endpoint = configuration["AWS_ENDPOINT_URL"] ??
            throw new InvalidOperationException("The local SQS queue requires the Floci endpoint from Aspire.");
        client = new AmazonSQSClient(new BasicAWSCredentials("test", "test"), new AmazonSQSConfig
        {
            ServiceURL = endpoint,
            AuthenticationRegion = configuration["AWS_REGION"] ?? configuration["AWS_DEFAULT_REGION"] ?? "us-east-1"
        });
    }

    public async Task EnsureCreatedAsync(CancellationToken token)
    {
        if (queue is not null)
            return;

        var created = await client.CreateQueueAsync(queueName, token);
        queue = new(created.QueueUrl, new SqsEvents(client, created.QueueUrl, new Dictionary<string, string>()));
    }

    public async ValueTask<bool> IsHealthyAsync(CancellationToken token)
    {
        if (queue is not { } active)
            return false;

        await client.GetQueueAttributesAsync(new GetQueueAttributesRequest
        {
            QueueUrl = active.Url,
            AttributeNames = ["QueueArn"]
        }, token);
        return true;
    }

    public ValueTask SendAsync(EventEnvelope envelope, CancellationToken cancellationToken) =>
        (queue ?? throw new InvalidOperationException("The local SQS queue is not ready.")).Sender
            .SendAsync(envelope, cancellationToken);

    public async Task ConsumePendingAsync(CancellationToken token)
    {
        if (queue is not { } active)
            return;

        ReceiveMessageResponse batch;
        try
        {
            batch = await client.ReceiveMessageAsync(new ReceiveMessageRequest
            {
                QueueUrl = active.Url,
                MaxNumberOfMessages = 10,
                WaitTimeSeconds = 0
            }, token);
        }
        catch (QueueDoesNotExistException)
        {
            queue = null;
            return;
        }
        foreach (var message in batch.Messages ?? [])
        {
            await events.ConsumeAsync(DurableEvents.Deserialize(message.Body), Guid.NewGuid().ToString("D"), "default",
                session => VisitEvents.Register(session, statements), token);
            await client.DeleteMessageAsync(active.Url, message.ReceiptHandle, token);
        }
    }

    public void Dispose() => client.Dispose();

    private sealed record Queue(string Url, SqsEvents Sender);
}
