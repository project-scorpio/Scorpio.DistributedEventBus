using System.Text.Json;

using Microsoft.Extensions.Logging;

namespace Scorpio.DistributedEventBus.RabbitMQ;

internal sealed class RabbitMqEventEnvelope
{
    public int Version { get; set; }

    public string EventName { get; set; } = string.Empty;

    public JsonElement Payload { get; set; }

    public Guid MessageId { get; set; }

    public DateTimeOffset OccurredAt { get; set; }

    public int DeliveryAttempt { get; set; }
}

internal sealed class RabbitMqEventTransport : IDistributedEventTransport
{
    internal const int EnvelopeVersion = 1;
    internal const string DirectExchangeType = "direct";
    internal const string FanoutExchangeType = "fanout";
    internal const string DeadLetterRoutingKey = "dead-letter";
    private static readonly JsonSerializerOptions EnvelopeSerializerOptions = new(JsonSerializerDefaults.Web);

    private readonly RabbitMqOptions _options;
    private readonly IRabbitMqConnectionFactory _connectionFactory;
    private readonly ILogger<RabbitMqEventTransport> _logger;
    private readonly SemaphoreSlim _initializationGate = new(1, 1);
    private readonly SemaphoreSlim _subscriptionGate = new(1, 1);
    private readonly SemaphoreSlim _publishGate = new(1, 1);
    private IRabbitMqConnection? _connection;
    private IRabbitMqChannel? _publishChannel;
    private IRabbitMqChannel? _consumeChannel;
    private Func<DistributedEventMessage, CancellationToken, Task<DeliveryAction>>? _handler;
    private string? _consumerTag;
    private bool _initialized;
    private bool _consumerStarted;
    private int _disposed;

    public RabbitMqEventTransport(
        RabbitMqOptions options,
        IRabbitMqConnectionFactory connectionFactory,
        ILogger<RabbitMqEventTransport> logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options.Validate();
    }

    public async Task PublishAsync(DistributedEventMessage message, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ValidateMessage(message);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var envelope = new RabbitMqEventEnvelope
        {
            Version = EnvelopeVersion,
            EventName = message.EventName,
            Payload = message.Payload,
            MessageId = message.MessageId,
            OccurredAt = message.OccurredAt,
            DeliveryAttempt = message.DeliveryAttempt
        };
        var body = JsonSerializer.SerializeToUtf8Bytes(envelope, EnvelopeSerializerOptions);
        var outgoing = new RabbitMqOutgoingMessage
        {
            Exchange = _options.ExchangeName,
            RoutingKey = message.EventName,
            Body = body,
            MessageId = message.MessageId.ToString("N"),
            EventName = message.EventName,
            Persistent = true
        };

        await _publishGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await _publishChannel!.PublishAsync(outgoing, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _publishGate.Release();
        }
    }

    public async Task SubscribeAsync(
        string eventName,
        Func<DistributedEventMessage, CancellationToken, Task<DeliveryAction>> handler,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ValidateEventName(eventName);
        if (handler == null)
        {
            throw new ArgumentNullException(nameof(handler));
        }

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await _subscriptionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_consumerStarted && !Equals(_handler, handler))
            {
                throw new InvalidOperationException(
                    "A RabbitMQ transport supports one message handler; subscribe to additional event names through the distributed event bus.");
            }

            await _consumeChannel!.QueueBindAsync(
                _options.QueueName,
                _options.ExchangeName,
                eventName,
                cancellationToken).ConfigureAwait(false);
            if (_consumerStarted)
            {
                return;
            }

            _handler = handler;
            try
            {
                _consumerTag = await _consumeChannel.ConsumeAsync(
                    _options.QueueName,
                    OnDeliveryAsync,
                    cancellationToken).ConfigureAwait(false);
                _consumerStarted = true;
            }
            catch
            {
                _handler = null;
                _consumerTag = null;
                throw;
            }
        }
        finally
        {
            _subscriptionGate.Release();
        }
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }

        await _initializationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            ThrowIfDisposed();
            var connection = await _connectionFactory.CreateAsync(cancellationToken).ConfigureAwait(false);
            IRabbitMqChannel? publishChannel = null;
            IRabbitMqChannel? consumeChannel = null;
            try
            {
                publishChannel = await connection.CreatePublishChannelAsync(cancellationToken).ConfigureAwait(false);
                consumeChannel = await connection.CreateConsumeChannelAsync(cancellationToken).ConfigureAwait(false);
                await publishChannel.ExchangeDeclareAsync(
                    _options.ExchangeName,
                    DirectExchangeType,
                    durable: true,
                    cancellationToken).ConfigureAwait(false);
                await publishChannel.ExchangeDeclareAsync(
                    _options.DeadLetterExchangeName,
                    FanoutExchangeType,
                    durable: true,
                    cancellationToken).ConfigureAwait(false);
                var queueArguments = new Dictionary<string, object?>
                {
                    ["x-dead-letter-exchange"] = _options.DeadLetterExchangeName,
                    ["x-dead-letter-routing-key"] = DeadLetterRoutingKey
                };
                await publishChannel.QueueDeclareAsync(
                    _options.QueueName,
                    durable: true,
                    queueArguments,
                    cancellationToken).ConfigureAwait(false);
                await publishChannel.QueueDeclareAsync(
                    _options.DeadLetterQueueName,
                    durable: true,
                    arguments: null,
                    cancellationToken).ConfigureAwait(false);
                await publishChannel.QueueBindAsync(
                    _options.DeadLetterQueueName,
                    _options.DeadLetterExchangeName,
                    DeadLetterRoutingKey,
                    cancellationToken).ConfigureAwait(false);
                await consumeChannel.SetPrefetchCountAsync(_options.PrefetchCount, cancellationToken).ConfigureAwait(false);

                _connection = connection;
                _publishChannel = publishChannel;
                _consumeChannel = consumeChannel;
                _initialized = true;
                connection = null!;
                publishChannel = null;
                consumeChannel = null;
            }
            finally
            {
                if (consumeChannel != null)
                {
                    await consumeChannel.DisposeAsync().ConfigureAwait(false);
                }

                if (publishChannel != null)
                {
                    await publishChannel.DisposeAsync().ConfigureAwait(false);
                }

                if (connection != null)
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _initializationGate.Release();
        }
    }

    private async Task OnDeliveryAsync(RabbitMqDelivery delivery, CancellationToken cancellationToken)
    {
        var message = TryDeserialize(delivery);
        if (message == null)
        {
            _logger.LogWarning(
                "Rejecting malformed distributed event delivery {DeliveryTag} with routing key {RoutingKey}.",
                delivery.DeliveryTag,
                delivery.RoutingKey);
            await TrySettleAsync(delivery.DeliveryTag, ack: false, requeue: false, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            var action = await _handler!(message, cancellationToken).ConfigureAwait(false);
            if (action == DeliveryAction.Acknowledge)
            {
                await TrySettleAsync(delivery.DeliveryTag, ack: true, requeue: false, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await TrySettleAsync(delivery.DeliveryTag, ack: false, requeue: false, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The consumer is shutting down; leave the delivery unacknowledged so
            // RabbitMQ can redeliver it after the client closes the channel.
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Distributed event handler failed for {EventName} delivery {DeliveryTag}; requeuing the delivery.",
                message.EventName,
                delivery.DeliveryTag);
            await TrySettleAsync(delivery.DeliveryTag, ack: false, requeue: true, cancellationToken).ConfigureAwait(false);
        }
    }

    private DistributedEventMessage? TryDeserialize(RabbitMqDelivery delivery)
    {
        try
        {
            var envelope = JsonSerializer.Deserialize<RabbitMqEventEnvelope>(delivery.Body.Span, EnvelopeSerializerOptions);
            if (envelope == null
                || envelope.Version != EnvelopeVersion
                || string.IsNullOrWhiteSpace(envelope.EventName)
                || !string.Equals(envelope.EventName, delivery.RoutingKey, StringComparison.Ordinal)
                || envelope.Payload.ValueKind == JsonValueKind.Undefined
                || envelope.MessageId == Guid.Empty
                || envelope.DeliveryAttempt < 1)
            {
                return null;
            }

            return new DistributedEventMessage
            {
                EventName = envelope.EventName,
                Payload = envelope.Payload,
                MessageId = envelope.MessageId,
                OccurredAt = envelope.OccurredAt,
                DeliveryAttempt = envelope.DeliveryAttempt
            };
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    private async Task TrySettleAsync(ulong deliveryTag, bool ack, bool requeue, CancellationToken cancellationToken)
    {
        try
        {
            if (ack)
            {
                await _consumeChannel!.AckAsync(deliveryTag, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _consumeChannel!.NackAsync(deliveryTag, requeue, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Failed to settle distributed event delivery {DeliveryTag} on RabbitMQ.",
                deliveryTag);
        }
    }

    private void ValidateMessage(DistributedEventMessage message)
    {
        if (message == null)
        {
            throw new ArgumentNullException(nameof(message));
        }

        ValidateEventName(message.EventName);
        if (message.Payload.ValueKind == JsonValueKind.Undefined)
        {
            throw new ArgumentException("The event payload must be a JSON value.", nameof(message));
        }

        if (message.MessageId == Guid.Empty)
        {
            throw new ArgumentException("The message identifier must not be empty.", nameof(message));
        }

        if (message.DeliveryAttempt < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(message), message.DeliveryAttempt, "DeliveryAttempt must be at least one.");
        }
    }

    private static void ValidateEventName(string? eventName)
    {
        if (string.IsNullOrWhiteSpace(eventName))
        {
            throw new ArgumentException("The event name must not be empty or whitespace.", nameof(eventName));
        }

        if (System.Text.Encoding.UTF8.GetByteCount(eventName) > 255)
        {
            throw new ArgumentException("The event name may not exceed 255 UTF-8 bytes.", nameof(eventName));
        }
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(RabbitMqEventTransport));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _initializationGate.WaitAsync().ConfigureAwait(false);
        await _publishGate.WaitAsync().ConfigureAwait(false);
        await _subscriptionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_connection == null)
            {
                return;
            }

            if (_consumerStarted && _consumeChannel != null && _consumerTag != null)
            {
                try
                {
                    await _consumeChannel.CancelConsumerAsync(_consumerTag, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "Failed to cancel the RabbitMQ consumer '{ConsumerTag}' during shutdown.", _consumerTag);
                }
            }

            try
            {
                if (_consumeChannel != null)
                {
                    await _consumeChannel.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                try
                {
                    if (_publishChannel != null)
                    {
                        await _publishChannel.DisposeAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    await _connection.DisposeAsync().ConfigureAwait(false);
                    _connection = null;
                    _publishChannel = null;
                    _consumeChannel = null;
                    _handler = null;
                    _consumerTag = null;
                    _consumerStarted = false;
                    _initialized = false;
                }
            }
        }
        finally
        {
            _subscriptionGate.Release();
            _publishGate.Release();
            _initializationGate.Release();
        }
    }
}
