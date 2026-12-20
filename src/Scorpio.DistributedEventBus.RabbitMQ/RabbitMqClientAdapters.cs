using System.Diagnostics.CodeAnalysis;

using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Scorpio.DistributedEventBus.RabbitMQ;

[ExcludeFromCodeCoverage]
internal sealed class RabbitMqConnectionFactoryAdapter : IRabbitMqConnectionFactory
{
    private readonly RabbitMqOptions _options;
    private readonly ConnectionFactory _factory;

    public RabbitMqConnectionFactoryAdapter(RabbitMqOptions options)
    {
        _options = options;
        _factory = new ConnectionFactory
        {
            HostName = options.HostName,
            Port = options.Port,
            VirtualHost = options.VirtualHost,
            UserName = options.UserName,
            Password = options.Password,
            AutomaticRecoveryEnabled = true,
            TopologyRecoveryEnabled = true,
            ClientProvidedName = "Scorpio.DistributedEventBus"
        };
    }

    public async Task<IRabbitMqConnection> CreateAsync(CancellationToken cancellationToken)
    {
        var connection = await _factory.CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
        return new RabbitMqConnectionAdapter(connection);
    }
}

[ExcludeFromCodeCoverage]
internal sealed class RabbitMqConnectionAdapter : IRabbitMqConnection
{
    private readonly IConnection _connection;

    public RabbitMqConnectionAdapter(IConnection connection)
    {
        _connection = connection;
    }

    public async Task<IRabbitMqChannel> CreatePublishChannelAsync(CancellationToken cancellationToken)
    {
        var options = new CreateChannelOptions(
            publisherConfirmationsEnabled: true,
            publisherConfirmationTrackingEnabled: true);
        return new RabbitMqChannelAdapter(await _connection.CreateChannelAsync(options, cancellationToken).ConfigureAwait(false));
    }

    public async Task<IRabbitMqChannel> CreateConsumeChannelAsync(CancellationToken cancellationToken)
    {
        return new RabbitMqChannelAdapter(await _connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false));
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}

[ExcludeFromCodeCoverage]
internal sealed class RabbitMqChannelAdapter : IRabbitMqChannel
{
    private readonly IChannel _channel;

    public RabbitMqChannelAdapter(IChannel channel)
    {
        _channel = channel;
    }

    public Task ExchangeDeclareAsync(string exchange, string exchangeType, bool durable, CancellationToken cancellationToken)
        => _channel.ExchangeDeclareAsync(exchange, exchangeType, durable, autoDelete: false, cancellationToken: cancellationToken);

    public Task QueueDeclareAsync(
        string queue,
        bool durable,
        IReadOnlyDictionary<string, object?>? arguments,
        CancellationToken cancellationToken)
        => _channel.QueueDeclareAsync(
            queue,
            durable,
            exclusive: false,
            autoDelete: false,
            arguments: arguments?.ToDictionary(pair => pair.Key, pair => pair.Value),
            noWait: false,
            cancellationToken: cancellationToken);

    public Task QueueBindAsync(string queue, string exchange, string routingKey, CancellationToken cancellationToken)
        => _channel.QueueBindAsync(queue, exchange, routingKey, cancellationToken: cancellationToken);

    public Task SetPrefetchCountAsync(ushort prefetchCount, CancellationToken cancellationToken)
        => _channel.BasicQosAsync(prefetchSize: 0, prefetchCount, global: false, cancellationToken);

    public Task PublishAsync(RabbitMqOutgoingMessage message, CancellationToken cancellationToken)
    {
        var properties = new BasicProperties
        {
            Persistent = message.Persistent,
            ContentType = "application/json",
            ContentEncoding = "utf-8",
            MessageId = message.MessageId,
            Type = message.EventName,
            DeliveryMode = message.Persistent ? DeliveryModes.Persistent : DeliveryModes.Transient
        };
        return _channel.BasicPublishAsync(
            message.Exchange,
            message.RoutingKey,
            mandatory: true,
            basicProperties: properties,
            body: message.Body,
            cancellationToken: cancellationToken).AsTask();
    }

    public async Task<string> ConsumeAsync(
        string queue,
        Func<RabbitMqDelivery, CancellationToken, Task> handler,
        CancellationToken cancellationToken)
    {
        var consumer = new AsyncEventingBasicConsumer(_channel);
        consumer.ReceivedAsync += (_, args) => handler(
            new RabbitMqDelivery
            {
                Body = args.Body,
                RoutingKey = args.RoutingKey,
                DeliveryTag = args.DeliveryTag,
                Redelivered = args.Redelivered
            },
            args.CancellationToken);
        return await _channel.BasicConsumeAsync(queue, autoAck: false, consumer, cancellationToken).ConfigureAwait(false);
    }

    public Task AckAsync(ulong deliveryTag, CancellationToken cancellationToken)
        => _channel.BasicAckAsync(deliveryTag, multiple: false, cancellationToken).AsTask();

    public Task NackAsync(ulong deliveryTag, bool requeue, CancellationToken cancellationToken)
        => _channel.BasicNackAsync(deliveryTag, multiple: false, requeue, cancellationToken).AsTask();

    public Task CancelConsumerAsync(string consumerTag, CancellationToken cancellationToken)
        => _channel.BasicCancelAsync(consumerTag, noWait: false, cancellationToken);

    public ValueTask DisposeAsync() => _channel.DisposeAsync();
}
