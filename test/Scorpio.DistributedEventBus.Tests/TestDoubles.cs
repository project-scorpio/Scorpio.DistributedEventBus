using System.Text.Json;
using System.Collections.Concurrent;

namespace Scorpio.DistributedEventBus.Tests;

internal sealed class FakeDistributedEventTransport : IDistributedEventTransport
{
    public List<DistributedEventMessage> Published { get; } = new();

    public Dictionary<string, Func<DistributedEventMessage, CancellationToken, Task<DeliveryAction>>> Subscribers { get; } = new(StringComparer.Ordinal);

    public int SubscribeCalls { get; private set; }

    public int DisposeCalls { get; private set; }

    public Exception? SubscribeException { get; set; }

    public Exception? PublishException { get; set; }

    public int PublishFailuresRemaining { get; set; }

    public Task PublishAsync(DistributedEventMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (PublishFailuresRemaining > 0)
        {
            PublishFailuresRemaining--;
            throw new InvalidOperationException("Simulated publish failure.");
        }

        if (PublishException != null)
        {
            throw PublishException;
        }

        Published.Add(message);
        return Task.CompletedTask;
    }

    public Task SubscribeAsync(
        string eventName,
        Func<DistributedEventMessage, CancellationToken, Task<DeliveryAction>> handler,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SubscribeCalls++;
        if (SubscribeException != null)
        {
            throw SubscribeException;
        }

        Subscribers[eventName] = handler;
        return Task.CompletedTask;
    }

    public async Task<DeliveryAction> DeliverAsync(DistributedEventMessage message, CancellationToken cancellationToken = default)
    {
        return await Subscribers[message.EventName](message, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        DisposeCalls++;
        return ValueTask.CompletedTask;
    }
}

public sealed class TestOrderCreated
{
    public string? OrderId { get; set; }

    public decimal Total { get; set; }
}

[DistributedEventName("tests.order-shipped")]
public sealed class TestOrderShipped
{
    public string? OrderId { get; set; }
}

public interface ITestEventContract
{
}

public readonly struct TestPointEvent
{
}

public enum TestColorEvent
{
    Red
}

public sealed class TestHandlerOne : IDistributedEventHandler<TestOrderShipped>
{
    public static int Calls { get; set; }

    public Task HandleAsync(TestOrderShipped eventData, CancellationToken cancellationToken = default)
    {
        Calls++;
        return Task.CompletedTask;
    }
}

public sealed class TestHandlerWithNullTask : IDistributedEventHandler<TestOrderShipped>
{
    public Task HandleAsync(TestOrderShipped eventData, CancellationToken cancellationToken = default)
    {
        return null!;
    }
}

public sealed class ScopedTestMarker
{
    public Guid Id { get; } = Guid.NewGuid();
}

public sealed class ScopedTrackedHandler : IDistributedEventHandler<TestOrderShipped>, IDisposable
{
    public static ConcurrentQueue<Guid> Seen { get; } = new();

    public static int DisposeCount;

    private readonly ScopedTestMarker _marker;

    public ScopedTrackedHandler(ScopedTestMarker marker)
    {
        _marker = marker;
    }

    public Task HandleAsync(TestOrderShipped eventData, CancellationToken cancellationToken = default)
    {
        Seen.Enqueue(_marker.Id);
        return Task.CompletedTask;
    }

    public void Dispose() => Interlocked.Increment(ref DisposeCount);

    public static void Reset()
    {
        Seen.Clear();
        Interlocked.Exchange(ref DisposeCount, 0);
    }
}
