namespace Scorpio.DistributedEventBus.RabbitMQ;

/// <summary>
/// Connection and topology settings for the RabbitMQ transport.
/// </summary>
public sealed class RabbitMqOptions
{
    public string HostName { get; set; } = "localhost";

    public int Port { get; set; } = 5672;

    public string VirtualHost { get; set; } = "/";

    public string UserName { get; set; } = "guest";

    public string Password { get; set; } = "guest";

    /// <summary>Durable direct exchange to which events are published.</summary>
    public string ExchangeName { get; set; } = "scorpio.distributed-events";

    /// <summary>Durable shared queue containing the subscriptions of this service instance.</summary>
    public string QueueName { get; set; } = "scorpio.distributed-events";

    /// <summary>Durable fanout exchange that receives messages rejected by the queue.</summary>
    public string DeadLetterExchangeName { get; set; } = "scorpio.distributed-events.dead-letter";

    /// <summary>Durable queue bound to the dead-letter exchange for operator inspection and replay.</summary>
    public string DeadLetterQueueName { get; set; } = "scorpio.distributed-events.dead-letter";

    /// <summary>Maximum outstanding unacknowledged deliveries on the consumer channel.</summary>
    public ushort PrefetchCount { get; set; } = 16;

    internal void Validate()
    {
        RequireNonEmpty(HostName, nameof(HostName));
        RequireNonEmpty(VirtualHost, nameof(VirtualHost));
        RequireNonEmpty(UserName, nameof(UserName));
        if (Port < 1 || Port > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(Port), Port, "Port must be between 1 and 65535.");
        }

        RequireBrokerName(ExchangeName, nameof(ExchangeName));
        RequireBrokerName(QueueName, nameof(QueueName));
        RequireBrokerName(DeadLetterExchangeName, nameof(DeadLetterExchangeName));
        RequireBrokerName(DeadLetterQueueName, nameof(DeadLetterQueueName));
        if (ExchangeName == DeadLetterExchangeName
            || QueueName == DeadLetterQueueName
            || ExchangeName == DeadLetterQueueName
            || DeadLetterExchangeName == QueueName)
        {
            throw new ArgumentException("The event and dead-letter exchanges and queues must use distinct names.", nameof(ExchangeName));
        }

        if (PrefetchCount == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(PrefetchCount), PrefetchCount, "PrefetchCount must be at least one.");
        }
    }

    private static void RequireNonEmpty(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{parameterName} must not be empty or whitespace.", parameterName);
        }
    }

    private static void RequireBrokerName(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{parameterName} must not be empty or whitespace.", parameterName);
        }

        if (value.Length > 255)
        {
            throw new ArgumentException($"{parameterName} may not exceed 255 characters.", parameterName);
        }

        if (value.StartsWith("amq.", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"{parameterName} may not use the broker-reserved 'amq.' prefix.", parameterName);
        }
    }
}
