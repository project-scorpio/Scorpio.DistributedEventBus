using System.Text.Json;

namespace Scorpio.DistributedEventBus;

internal sealed class DefaultDistributedEventBus : IDistributedEventBus
{
    private readonly IDistributedEventTransport _transport;
    private readonly DistributedEventBusOptions _options;
    private readonly object _sync = new();
    private readonly Dictionary<string, List<HandlerRegistration>> _handlers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _transportSubscriptions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _subscriptionGate = new(1, 1);
    private int _disposed;

    public DefaultDistributedEventBus(IDistributedEventTransport transport, DistributedEventBusOptions options)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
    }

    public async Task PublishAsync<TEvent>(TEvent eventData, CancellationToken cancellationToken = default)
        where TEvent : class
    {
        ThrowIfDisposed();
        if (eventData == null)
        {
            throw new ArgumentNullException(nameof(eventData));
        }

        var eventName = DistributedEventNames.GetEventName<TEvent>();
        var message = new DistributedEventMessage
        {
            EventName = eventName,
            Payload = JsonSerializer.SerializeToElement(eventData, typeof(TEvent), _options.SerializerOptions),
            MessageId = Guid.NewGuid(),
            OccurredAt = DateTimeOffset.UtcNow,
            DeliveryAttempt = 1
        };
        await _transport.PublishAsync(message, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IDisposable> SubscribeAsync<TEvent>(
        Func<TEvent, CancellationToken, Task> handler,
        CancellationToken cancellationToken = default)
        where TEvent : class
    {
        ThrowIfDisposed();
        if (handler == null)
        {
            throw new ArgumentNullException(nameof(handler));
        }

        var eventName = DistributedEventNames.GetEventName<TEvent>();
        var registration = new HandlerRegistration(
            typeof(TEvent),
            (eventData, token) => handler((TEvent)eventData, token)
                ?? throw new InvalidOperationException("A distributed event handler returned a null Task."));
        await SubscribeCoreAsync(eventName, registration, cancellationToken).ConfigureAwait(false);
        return new Subscription(this, eventName, registration);
    }

    internal async Task SubscribeCoreAsync(
        string eventName,
        Type eventType,
        DistributedEventHandlerInvoker invoker,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (invoker == null)
        {
            throw new ArgumentNullException(nameof(invoker));
        }

        await SubscribeCoreAsync(
            eventName,
            new HandlerRegistration(eventType ?? throw new ArgumentNullException(nameof(eventType)), invoker),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task SubscribeCoreAsync(
        string eventName,
        HandlerRegistration registration,
        CancellationToken cancellationToken)
    {
        await _subscriptionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var added = false;
        try
        {
            ThrowIfDisposed();
            lock (_sync)
            {
                if (!_handlers.TryGetValue(eventName, out var list))
                {
                    list = new List<HandlerRegistration>();
                    _handlers.Add(eventName, list);
                }

                list.Add(registration);
                added = true;
            }

            if (!_transportSubscriptions.Contains(eventName))
            {
                // Register the local handler first: the transport may deliver on another
                // thread as soon as SubscribeAsync binds the queue and starts its consumer.
                await _transport.SubscribeAsync(eventName, ProcessAsync, cancellationToken).ConfigureAwait(false);
                _transportSubscriptions.Add(eventName);
            }
        }
        catch
        {
            if (added)
            {
                Remove(eventName, registration);
            }

            throw;
        }
        finally
        {
            _subscriptionGate.Release();
        }
    }

    private async Task<DeliveryAction> ProcessAsync(DistributedEventMessage message, CancellationToken cancellationToken)
    {
        var registrations = GetHandlers(message.EventName);
        if (registrations.Count == 0)
        {
            return DeliveryAction.Acknowledge;
        }

        var invocations = new List<(HandlerRegistration Registration, object EventData)>(registrations.Count);
        foreach (var registration in registrations)
        {
            object? eventData;
            try
            {
                if (message.Payload.ValueKind == JsonValueKind.Undefined)
                {
                    return DeliveryAction.DeadLetter;
                }

                eventData = message.Payload.Deserialize(registration.EventType, _options.SerializerOptions);
            }
            catch (JsonException)
            {
                return DeliveryAction.DeadLetter;
            }

            if (eventData == null)
            {
                return DeliveryAction.DeadLetter;
            }

            invocations.Add((registration, eventData));
        }

        foreach (var invocation in invocations)
        {
            try
            {
                await invocation.Registration.Invoker(invocation.EventData, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                return await HandleFailureAsync(message, cancellationToken).ConfigureAwait(false);
            }
        }

        return DeliveryAction.Acknowledge;
    }

    private async Task<DeliveryAction> HandleFailureAsync(DistributedEventMessage message, CancellationToken cancellationToken)
    {
        if (message.DeliveryAttempt >= _options.MaxDeliveryAttempts)
        {
            return DeliveryAction.DeadLetter;
        }

        if (_options.RetryDelay > TimeSpan.Zero)
        {
            await Task.Delay(_options.RetryDelay, cancellationToken).ConfigureAwait(false);
        }

        // The transport keeps the original delivery unacknowledged until this publish
        // succeeds. A failed publish therefore leaves the original available for redelivery.
        var retry = message with { DeliveryAttempt = message.DeliveryAttempt + 1 };
        await _transport.PublishAsync(retry, cancellationToken).ConfigureAwait(false);
        return DeliveryAction.Acknowledge;
    }

    private List<HandlerRegistration> GetHandlers(string eventName)
    {
        lock (_sync)
        {
            return _handlers.TryGetValue(eventName, out var registrations)
                ? new List<HandlerRegistration>(registrations)
                : new List<HandlerRegistration>();
        }
    }

    private void Remove(string eventName, HandlerRegistration registration)
    {
        lock (_sync)
        {
            if (_handlers.TryGetValue(eventName, out var registrations))
            {
                registrations.Remove(registration);
                if (registrations.Count == 0)
                {
                    _handlers.Remove(eventName);
                }
            }
        }
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(DefaultDistributedEventBus));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _transport.DisposeAsync().ConfigureAwait(false);
        _subscriptionGate.Dispose();
    }

    private sealed class HandlerRegistration
    {
        public HandlerRegistration(Type eventType, DistributedEventHandlerInvoker invoker)
        {
            EventType = eventType;
            Invoker = invoker;
        }

        public Type EventType { get; }

        public DistributedEventHandlerInvoker Invoker { get; }
    }

    private sealed class Subscription : IDisposable
    {
        private DefaultDistributedEventBus? _bus;
        private readonly string _eventName;
        private readonly HandlerRegistration _registration;

        public Subscription(DefaultDistributedEventBus bus, string eventName, HandlerRegistration registration)
        {
            _bus = bus;
            _eventName = eventName;
            _registration = registration;
        }

        public void Dispose()
        {
            var bus = Interlocked.Exchange(ref _bus, null);
            bus?.Remove(_eventName, _registration);
        }
    }
}
