using System.Text.Json;

namespace Scorpio.DistributedEventBus;

/// <summary>
/// Transport envelope. Payload is kept as JSON so a transport never has to understand application event types.
/// </summary>
public sealed record DistributedEventMessage
{
    public required string EventName { get; init; }

    public required JsonElement Payload { get; init; }

    public Guid MessageId { get; init; }

    public DateTimeOffset OccurredAt { get; init; }

    /// <summary>One-based delivery number; it increases each time the bus schedules a retry.</summary>
    public int DeliveryAttempt { get; init; }
}

/// <summary>
/// How a transport must settle a delivered broker message after its callback returns.
/// </summary>
public enum DeliveryAction
{
    /// <summary>Remove the message from the queue.</summary>
    Acknowledge,

    /// <summary>Reject without requeue so a dead-letter policy can retain the message.</summary>
    DeadLetter
}

/// <summary>
/// Low-level broker boundary used by <see cref="DefaultDistributedEventBus"/>. Custom transports implement this contract.
/// </summary>
public interface IDistributedEventTransport : IAsyncDisposable
{
    Task PublishAsync(DistributedEventMessage message, CancellationToken cancellationToken = default);

    Task SubscribeAsync(
        string eventName,
        Func<DistributedEventMessage, CancellationToken, Task<DeliveryAction>> handler,
        CancellationToken cancellationToken = default);
}
