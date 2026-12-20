using Microsoft.Extensions.Logging;

namespace Scorpio.DistributedEventBus.RabbitMQ.Tests;

internal sealed class TestLogEntry
{
    public required LogLevel Level { get; init; }
    public Exception? Exception { get; init; }
    public required string Message { get; init; }
}

internal sealed class TestLogger<T> : ILogger<T>
{
    private readonly object _sync = new();
    private readonly List<TestLogEntry> _entries = new();
    public TestLogEntry[] Entries
    {
        get
        {
            lock (_sync)
            {
                return _entries.ToArray();
            }
        }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_sync)
        {
            _entries.Add(new TestLogEntry { Level = logLevel, Exception = exception, Message = formatter(state, exception) });
        }
    }
}

internal sealed class FakeRabbitMqConnectionFactory : IRabbitMqConnectionFactory
{
    public List<FakeRabbitMqConnection> Connections { get; } = new();
    public int CreateCalls { get; private set; }
    public Exception? CreateException { get; set; }
    public Action<FakeRabbitMqConnection>? OnConnectionCreated { get; set; }

    public Task<IRabbitMqConnection> CreateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CreateCalls++;
        if (CreateException != null)
        {
            throw CreateException;
        }

        var connection = new FakeRabbitMqConnection();
        OnConnectionCreated?.Invoke(connection);
        Connections.Add(connection);
        return Task.FromResult<IRabbitMqConnection>(connection);
    }
}

internal sealed class FakeRabbitMqConnection : IRabbitMqConnection
{
    public FakeRabbitMqChannel PublishChannel { get; } = new("publish");
    public FakeRabbitMqChannel ConsumeChannel { get; } = new("consume");
    public int CreatePublishCalls { get; private set; }
    public int CreateConsumeCalls { get; private set; }
    public int DisposeCalls { get; private set; }
    public Exception? CreatePublishException { get; set; }
    public Exception? CreateConsumeException { get; set; }

    public Task<IRabbitMqChannel> CreatePublishChannelAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CreatePublishCalls++;
        if (CreatePublishException != null)
        {
            throw CreatePublishException;
        }

        return Task.FromResult<IRabbitMqChannel>(PublishChannel);
    }

    public Task<IRabbitMqChannel> CreateConsumeChannelAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CreateConsumeCalls++;
        if (CreateConsumeException != null)
        {
            throw CreateConsumeException;
        }

        return Task.FromResult<IRabbitMqChannel>(ConsumeChannel);
    }

    public ValueTask DisposeAsync()
    {
        DisposeCalls++;
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeRabbitMqChannel : IRabbitMqChannel
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Queue<Exception>> _failures = new(StringComparer.Ordinal);
    private readonly List<string> _operations = new();
    private readonly List<(string Exchange, string Type, bool Durable)> _exchanges = new();
    private readonly List<(string Queue, bool Durable, IReadOnlyDictionary<string, object?>? Arguments)> _queueDeclarations = new();
    private readonly List<(string Queue, string Exchange, string RoutingKey)> _bindings = new();
    private readonly List<RabbitMqOutgoingMessage> _published = new();
    private readonly List<(ulong DeliveryTag, bool Ack, bool Requeue)> _settlements = new();
    private readonly List<string> _canceledConsumers = new();

    public FakeRabbitMqChannel(string kind) => Kind = kind;
    public string Kind { get; }
    public int DisposeCalls { get; private set; }
    public int ConsumerCalls { get; private set; }
    public int PrefetchCount { get; private set; }
    public string? ConsumedQueue { get; private set; }
    public string? ConsumerTag { get; set; } = "consumer-tag";
    public Func<RabbitMqDelivery, CancellationToken, Task>? ConsumerHandler { get; private set; }
    public string[] Operations { get { lock (_sync) return _operations.ToArray(); } }
    public (string Exchange, string Type, bool Durable)[] Exchanges { get { lock (_sync) return _exchanges.ToArray(); } }
    public (string Queue, bool Durable, IReadOnlyDictionary<string, object?>? Arguments)[] QueueDeclarations { get { lock (_sync) return _queueDeclarations.ToArray(); } }
    public (string Queue, string Exchange, string RoutingKey)[] Bindings { get { lock (_sync) return _bindings.ToArray(); } }
    public RabbitMqOutgoingMessage[] Published { get { lock (_sync) return _published.ToArray(); } }
    public (ulong DeliveryTag, bool Ack, bool Requeue)[] Settlements { get { lock (_sync) return _settlements.ToArray(); } }
    public string[] CanceledConsumers { get { lock (_sync) return _canceledConsumers.ToArray(); } }

    public void FailNext(string operation, Exception? exception = null)
    {
        lock (_sync)
        {
            if (!_failures.TryGetValue(operation, out var queue))
            {
                queue = new Queue<Exception>();
                _failures[operation] = queue;
            }

            queue.Enqueue(exception ?? new InvalidOperationException("Simulated " + operation + " failure."));
        }
    }

    private void Record(string operation)
    {
        lock (_sync)
        {
            _operations.Add(operation);
            if (_failures.TryGetValue(operation, out var queue) && queue.Count > 0)
            {
                throw queue.Dequeue();
            }
        }
    }

    public Task ExchangeDeclareAsync(string exchange, string exchangeType, bool durable, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Record("ExchangeDeclare");
        lock (_sync)
        {
            _exchanges.Add((exchange, exchangeType, durable));
        }
        return Task.CompletedTask;
    }

    public Task QueueDeclareAsync(string queue, bool durable, IReadOnlyDictionary<string, object?>? arguments, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Record("QueueDeclare");
        lock (_sync)
        {
            _queueDeclarations.Add((queue, durable, arguments));
        }
        return Task.CompletedTask;
    }

    public Task QueueBindAsync(string queue, string exchange, string routingKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Record("QueueBind");
        lock (_sync)
        {
            _bindings.Add((queue, exchange, routingKey));
        }
        return Task.CompletedTask;
    }

    public Task SetPrefetchCountAsync(ushort prefetchCount, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Record("SetPrefetch");
        PrefetchCount = prefetchCount;
        return Task.CompletedTask;
    }

    public Task PublishAsync(RabbitMqOutgoingMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Record("Publish");
        lock (_sync)
        {
            _published.Add(message);
        }
        return Task.CompletedTask;
    }

    public Task<string> ConsumeAsync(string queue, Func<RabbitMqDelivery, CancellationToken, Task> handler, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ConsumerCalls++;
        Record("Consume");
        ConsumerHandler = handler;
        ConsumedQueue = queue;
        return Task.FromResult(ConsumerTag!);
    }

    public Task AckAsync(ulong deliveryTag, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Record("Ack");
        lock (_sync)
        {
            _settlements.Add((deliveryTag, true, false));
        }
        return Task.CompletedTask;
    }

    public Task NackAsync(ulong deliveryTag, bool requeue, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Record("Nack");
        lock (_sync)
        {
            _settlements.Add((deliveryTag, false, requeue));
        }
        return Task.CompletedTask;
    }

    public Task CancelConsumerAsync(string consumerTag, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            _canceledConsumers.Add(consumerTag);
        }
        Record("CancelConsumer");
        return Task.CompletedTask;
    }

    public async Task DeliverAsync(RabbitMqDelivery delivery, CancellationToken cancellationToken = default)
    {
        var handler = ConsumerHandler ?? throw new InvalidOperationException("No consumer was started.");
        await handler(delivery, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        DisposeCalls++;
        return ValueTask.CompletedTask;
    }
}
