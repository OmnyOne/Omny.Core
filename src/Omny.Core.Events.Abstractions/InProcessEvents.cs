namespace Omny.Core.Events;

/// <summary>Register subscriptions at startup. Publishing awaits each subscriber in registration order.</summary>
public sealed class InProcessEvents : IEventPublisher
{
    private readonly Dictionary<Type, object> subscriptions = [];

    public void Subscribe<T>(Func<T, CancellationToken, ValueTask> handler)
    {
        if (!subscriptions.TryGetValue(typeof(T), out var entries))
            subscriptions.Add(typeof(T), entries = new List<Func<T, CancellationToken, ValueTask>>());

        ((List<Func<T, CancellationToken, ValueTask>>)entries).Add(handler);
    }

    public async ValueTask PublishAsync<T>(T message, CancellationToken cancellationToken = default)
    {
        if (!subscriptions.TryGetValue(typeof(T), out var entries))
            return;

        foreach (var handler in (List<Func<T, CancellationToken, ValueTask>>)entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await handler(message, cancellationToken);
        }
    }
}
