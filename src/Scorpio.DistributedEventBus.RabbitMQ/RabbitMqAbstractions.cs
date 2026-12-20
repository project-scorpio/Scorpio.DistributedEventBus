namespace Scorpio.DistributedEventBus.RabbitMQ;

internal sealed class RabbitMqOutgoingMessage
{
    public required string Exchange { get; init; }

    public required string RoutingKey { get; init; }

    public required ReadOnlyMemory<byte> Body { get; init; }

    public required string MessageId { get; init; }

    public required string EventName { get; init; }

    public required bool Persistent { get; init; }
}

internal sealed class RabbitMqDelivery
{
    public required ReadOnlyMemory<byte> Body { get; init; }

    public required string RoutingKey { get; init; }

    public required ulong DeliveryTag { get; init; }

    public required bool Redelivered { get; init; }
}

internal interface IRabbitMqConnectionFactory
{
    Task<IRabbitMqConnection> CreateAsync(CancellationToken cancellationToken);
}

internal interface IRabbitMqConnection : IAsyncDisposable
{
    Task<IRabbitMqChannel> CreatePublishChannelAsync(CancellationToken cancellationToken);

    Task<IRabbitMqChannel> CreateConsumeChannelAsync(CancellationToken cancellationToken);
}

internal interface IRabbitMqChannel : IAsyncDisposable
{
    Task ExchangeDeclareAsync(string exchange, string exchangeType, bool durable, CancellationToken cancellationToken);

    Task QueueDeclareAsync(
        string queue,
        bool durable,
        IReadOnlyDictionary<string, object?>? arguments,
        CancellationToken cancellationToken);

    Task QueueBindAsync(string queue, string exchange, string routingKey, CancellationToken cancellationToken);

    Task SetPrefetchCountAsync(ushort prefetchCount, CancellationToken cancellationToken);

    Task PublishAsync(RabbitMqOutgoingMessage message, CancellationToken cancellationToken);

    Task<string> ConsumeAsync(
        string queue,
        Func<RabbitMqDelivery, CancellationToken, Task> handler,
        CancellationToken cancellationToken);

    Task AckAsync(ulong deliveryTag, CancellationToken cancellationToken);

    Task NackAsync(ulong deliveryTag, bool requeue, CancellationToken cancellationToken);

    Task CancelConsumerAsync(string consumerTag, CancellationToken cancellationToken);
}
