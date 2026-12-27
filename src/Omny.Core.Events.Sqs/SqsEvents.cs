using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.SQS;
using Amazon.SQS.Model;
using Omny.Core.Events.Postgres;

namespace Omny.Core.Events.Sqs;

public sealed class SqsEvents(IAmazonSQS client, string defaultQueue, IReadOnlyDictionary<string, string> routes)
    : IEventTransport
{
    public async ValueTask SendAsync(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        await client.SendMessageAsync(new SendMessageRequest
        {
            QueueUrl = routes.GetValueOrDefault(envelope.Type, defaultQueue),
            MessageBody = DurableEvents.Serialize(envelope)
        }, cancellationToken);
    }

    public static SqsEvents FromEnvironment(IAmazonSQS client) => new(client,
        Environment.GetEnvironmentVariable("OMNY_SQS_DEFAULT_QUEUE")
            ?? throw new InvalidOperationException("OMNY_SQS_DEFAULT_QUEUE is required."),
        JsonSerializer.Deserialize(Environment.GetEnvironmentVariable("OMNY_SQS_EVENT_QUEUES") ?? "{}",
            QueueJson.Default.DictionaryStringString) ?? new());
}

[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class QueueJson : JsonSerializerContext;
