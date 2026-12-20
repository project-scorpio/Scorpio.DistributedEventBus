namespace Scorpio.DistributedEventBus;

/// <summary>
/// Publishes events to other processes through a configured distributed transport.
/// </summary>
public interface IDistributedEventBus : IAsyncDisposable
{
    /// <summary>
    /// Publishes an event. Delivery is at-least-once and only includes queues bound when the message reaches the broker.
    /// </summary>
    Task PublishAsync<TEvent>(TEvent eventData, CancellationToken cancellationToken = default)
        where TEvent : class;

    /// <summary>
    /// Registers an in-process callback for one remote event. Disposing the result removes this callback.
    /// </summary>
    Task<IDisposable> SubscribeAsync<TEvent>(
        Func<TEvent, CancellationToken, Task> handler,
        CancellationToken cancellationToken = default)
        where TEvent : class;
}

/// <summary>
/// Handles a distributed event. Handlers must be idempotent because delivery is at-least-once.
/// </summary>
public interface IDistributedEventHandler<TEvent>
    where TEvent : class
{
    Task HandleAsync(TEvent eventData, CancellationToken cancellationToken = default);
}
