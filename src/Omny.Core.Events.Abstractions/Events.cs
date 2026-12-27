namespace Omny.Core.Events;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
public sealed class OmnyEventAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class EventHandlerAttribute : Attribute;

public interface IEventPublisher
{
    ValueTask PublishAsync<T>(T message, CancellationToken cancellationToken = default);
}
