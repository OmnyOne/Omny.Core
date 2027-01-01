using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Omny.Core.Events;

public sealed record EventUserContext(string Issuer, string Subject);

public sealed record EventEnvelope(Guid Id, string Type, string SourceId, string TenantId, DateTimeOffset OccurredAt,
    JsonElement Payload, string? TraceParent, string? TraceState, EventUserContext? UserContext = null,
    string? RootTraceId = null);

/// <param name="LastAttempt">The transport will not deliver the event again if this attempt fails.</param>
public sealed record EventDelivery(EventEnvelope Envelope, string InvocationId, bool LastAttempt = false);

public static class DurableEvents
{
    public const string ActivitySourceName = "Omny.Events";
    public static ActivitySource Tracing { get; } = new(ActivitySourceName);

    public static EventEnvelope Create<T>(string type, string sourceId, string tenantId, T value, JsonTypeInfo<T> json,
        EventUserContext? userContext = null) =>
        new(Guid.NewGuid(), type, sourceId, tenantId, DateTimeOffset.UtcNow, JsonSerializer.SerializeToElement(value, json),
            Activity.Current?.Id, Activity.Current?.TraceStateString, userContext, Activity.Current?.TraceId.ToString());

    public static string Serialize(EventEnvelope envelope) =>
        JsonSerializer.Serialize(envelope, EnvelopeJson.Default.EventEnvelope);

    public static EventEnvelope Deserialize(string body) =>
        JsonSerializer.Deserialize(body, EnvelopeJson.Default.EventEnvelope)
        ?? throw new JsonException("The event message was empty.");
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(EventEnvelope))]
internal partial class EnvelopeJson : JsonSerializerContext;

public sealed class DurableEventHandlers(JsonSerializerContext payloads)
{
    private readonly Dictionary<string, List<Func<EventDelivery, CancellationToken, ValueTask>>> handlers =
        new(StringComparer.Ordinal);

    public void Subscribe<T>(string type, Func<T, EventDelivery, CancellationToken, ValueTask> handler)
    {
        if (payloads.GetTypeInfo(typeof(T)) is not JsonTypeInfo<T> metadata)
            throw new InvalidOperationException($"Register source-generated JSON metadata for event {type}.");
        Subscribe(type, metadata, handler);
    }

    /// <summary>For events whose payload metadata comes from another library's context.</summary>
    public void Subscribe<T>(string type, JsonTypeInfo<T> metadata, Func<T, EventDelivery, CancellationToken, ValueTask> handler)
    {
        if (!handlers.TryGetValue(type, out var subscribers))
            handlers.Add(type, subscribers = []);

        subscribers.Add((delivery, token) =>
        {
            var value = delivery.Envelope.Payload.Deserialize(metadata)
                ?? throw new JsonException($"The payload for {type} was empty.");
            return handler(value, delivery, token);
        });
    }

    public async ValueTask DispatchAsync(EventDelivery delivery, CancellationToken token)
    {
        if (!handlers.TryGetValue(delivery.Envelope.Type, out var subscribers))
            throw new InvalidOperationException($"No handler was registered for {delivery.Envelope.Type}.");
        foreach (var handler in subscribers)
            await handler(delivery, token);
    }
}
