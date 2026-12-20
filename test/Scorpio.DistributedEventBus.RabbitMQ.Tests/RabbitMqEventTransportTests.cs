using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Logging;

using Shouldly;

using Xunit;

namespace Scorpio.DistributedEventBus.RabbitMQ.Tests;

public sealed class RabbitMqEventTransportTests
{
    private const string EventName = "tests.order-created";
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static DistributedEventMessage CreateMessage(string eventName = EventName) => new()
    {
        EventName = eventName,
        Payload = JsonSerializer.SerializeToElement(new { orderId = "A-42", total = 12.50m }),
        MessageId = Guid.NewGuid(),
        OccurredAt = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero),
        DeliveryAttempt = 2
    };

    private static byte[] SerializeEnvelope(DistributedEventMessage message)
    {
        var envelope = new RabbitMqEventEnvelope
        {
            Version = RabbitMqEventTransport.EnvelopeVersion,
            EventName = message.EventName,
            Payload = message.Payload,
            MessageId = message.MessageId,
            OccurredAt = message.OccurredAt,
            DeliveryAttempt = message.DeliveryAttempt
        };
        return JsonSerializer.SerializeToUtf8Bytes(envelope, WebJson);
    }

    private static byte[] Serialize(object value) => JsonSerializer.SerializeToUtf8Bytes(value, WebJson);

    private static RabbitMqOptions CreateOptions() => new()
    {
        HostName = "broker.test",
        ExchangeName = "tests.events",
        QueueName = "tests.events.queue",
        DeadLetterExchangeName = "tests.events.dlx",
        DeadLetterQueueName = "tests.events.dlq",
        PrefetchCount = 7
    };

    private sealed class Harness : IAsyncDisposable
    {
        public Harness(Action<RabbitMqOptions>? configure = null)
        {
            var options = CreateOptions();
            configure?.Invoke(options);
            Options = options;
            Factory = new FakeRabbitMqConnectionFactory();
            Logger = new TestLogger<RabbitMqEventTransport>();
            Transport = new RabbitMqEventTransport(options, Factory, Logger);
        }

        public RabbitMqOptions Options { get; }
        public FakeRabbitMqConnectionFactory Factory { get; }
        public TestLogger<RabbitMqEventTransport> Logger { get; }
        public RabbitMqEventTransport Transport { get; }
        public FakeRabbitMqConnection Connection => Factory.Connections.Last();

        public ValueTask DisposeAsync() => Transport.DisposeAsync();
    }

    [Fact]
    public void Constructor_RejectsNullDependenciesAndInvalidOptions()
    {
        var factory = new FakeRabbitMqConnectionFactory();
        var logger = new TestLogger<RabbitMqEventTransport>();
        Should.Throw<ArgumentNullException>(() => new RabbitMqEventTransport(null!, factory, logger));
        Should.Throw<ArgumentNullException>(() => new RabbitMqEventTransport(CreateOptions(), null!, logger));
        Should.Throw<ArgumentNullException>(() => new RabbitMqEventTransport(CreateOptions(), factory, null!));
        Should.Throw<ArgumentException>(() => new RabbitMqEventTransport(new RabbitMqOptions { HostName = "" }, factory, logger));
    }

    [Fact]
    public async Task Publish_InitializesDurableTopologyAndSerializesEnvelope()
    {
        await using var harness = new Harness();
        var transport = harness.Transport;
        var message = CreateMessage();

        await transport.PublishAsync(message);

        harness.Factory.CreateCalls.ShouldBe(1);
        var connection = harness.Connection;
        connection.CreatePublishCalls.ShouldBe(1);
        connection.CreateConsumeCalls.ShouldBe(1);
        var publish = connection.PublishChannel;
        var consume = connection.ConsumeChannel;
        publish.Operations.ShouldBe(new[] { "ExchangeDeclare", "ExchangeDeclare", "QueueDeclare", "QueueDeclare", "QueueBind", "Publish" });
        consume.Operations.ShouldBe(new[] { "SetPrefetch" });
        consume.PrefetchCount.ShouldBe(7);

        publish.Exchanges.ShouldBe(new[]
        {
            ("tests.events", RabbitMqEventTransport.DirectExchangeType, true),
            ("tests.events.dlx", RabbitMqEventTransport.FanoutExchangeType, true)
        });
        publish.QueueDeclarations.Length.ShouldBe(2);
        publish.QueueDeclarations[0].Queue.ShouldBe("tests.events.queue");
        publish.QueueDeclarations[0].Durable.ShouldBeTrue();
        publish.QueueDeclarations[0].Arguments.ShouldNotBeNull();
        publish.QueueDeclarations[0].Arguments!["x-dead-letter-exchange"].ShouldBe("tests.events.dlx");
        publish.QueueDeclarations[0].Arguments!["x-dead-letter-routing-key"].ShouldBe(RabbitMqEventTransport.DeadLetterRoutingKey);
        publish.QueueDeclarations[1].Queue.ShouldBe("tests.events.dlq");
        publish.QueueDeclarations[1].Durable.ShouldBeTrue();
        publish.QueueDeclarations[1].Arguments.ShouldBeNull();
        publish.Bindings.ShouldBe(new[] { ("tests.events.dlq", "tests.events.dlx", RabbitMqEventTransport.DeadLetterRoutingKey) });

        var outgoing = publish.Published.ShouldHaveSingleItem();
        outgoing.Exchange.ShouldBe("tests.events");
        outgoing.RoutingKey.ShouldBe(EventName);
        outgoing.EventName.ShouldBe(EventName);
        outgoing.MessageId.ShouldBe(message.MessageId.ToString("N"));
        outgoing.Persistent.ShouldBeTrue();
        var envelope = JsonSerializer.Deserialize<RabbitMqEventEnvelope>(outgoing.Body.Span, WebJson);
        envelope.ShouldNotBeNull();
        envelope.Version.ShouldBe(RabbitMqEventTransport.EnvelopeVersion);
        envelope.EventName.ShouldBe(EventName);
        envelope.Payload.GetProperty("orderId").GetString().ShouldBe("A-42");
        envelope.Payload.GetProperty("total").GetDecimal().ShouldBe(12.50m);
        envelope.MessageId.ShouldBe(message.MessageId);
        envelope.OccurredAt.ShouldBe(message.OccurredAt);
        envelope.DeliveryAttempt.ShouldBe(2);
    }

    [Fact]
    public async Task Publish_ReusesInitializedTransportAndReleasesGateAfterFailure()
    {
        await using var h = new Harness();
        await h.Transport.PublishAsync(CreateMessage());
        var channel = h.Connection.PublishChannel;
        channel.FailNext("Publish", new IOException("broker unavailable"));

        await Should.ThrowAsync<IOException>(() => h.Transport.PublishAsync(CreateMessage()));
        await h.Transport.PublishAsync(CreateMessage(EventName + ".second"));

        h.Factory.CreateCalls.ShouldBe(1);
        channel.Published.Length.ShouldBe(2);
        channel.Published[1].RoutingKey.ShouldBe(EventName + ".second");
        h.Connection.ConsumeChannel.ConsumerCalls.ShouldBe(0);
    }

    [Fact]
    public async Task Publish_RetriesInitializationAfterConnectionCreationFailure()
    {
        await using var h = new Harness();
        h.Factory.CreateException = new IOException("offline");

        await Should.ThrowAsync<IOException>(() => h.Transport.PublishAsync(CreateMessage()));
        h.Factory.Connections.ShouldBeEmpty();

        h.Factory.CreateException = null;
        await h.Transport.PublishAsync(CreateMessage());
        h.Factory.CreateCalls.ShouldBe(2);
        h.Factory.Connections.ShouldHaveSingleItem().PublishChannel.Published.ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Publish_DisposesEachResourceAlreadyCreatedWhenTopologyInitializationFails(int failurePoint)
    {
        await using var h = new Harness();
        h.Factory.OnConnectionCreated = connection =>
        {
            if (failurePoint == 0)
            {
                connection.CreatePublishException = new IOException("publish channel failed");
            }
            else if (failurePoint == 1)
            {
                connection.CreateConsumeException = new IOException("consume channel failed");
            }
            else
            {
                connection.ConsumeChannel.FailNext("SetPrefetch", new IOException("prefetch failed"));
            }
        };

        await Should.ThrowAsync<IOException>(() => h.Transport.PublishAsync(CreateMessage()));

        var failed = h.Connection;
        failed.DisposeCalls.ShouldBe(1);
        failed.PublishChannel.DisposeCalls.ShouldBe(failurePoint == 0 ? 0 : 1);
        failed.ConsumeChannel.DisposeCalls.ShouldBe(failurePoint == 2 ? 1 : 0);
        failed.PublishChannel.Published.ShouldBeEmpty();
        h.Factory.Connections.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Publish_ValidatesMessageAndCancellationBeforeConnecting()
    {
        await using var h = new Harness();
        await Should.ThrowAsync<ArgumentNullException>(() => h.Transport.PublishAsync(null!));
        var invalid = new[]
        {
            CreateMessage(""),
            CreateMessage("   "),
            CreateMessage(new string('é', 128)),
            CreateMessage() with { Payload = default },
            CreateMessage() with { MessageId = Guid.Empty },
            CreateMessage() with { DeliveryAttempt = 0 }
        };
        foreach (var message in invalid)
        {
            await Should.ThrowAsync<ArgumentException>(() => h.Transport.PublishAsync(message));
        }

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => h.Transport.PublishAsync(CreateMessage(), cts.Token));
        h.Factory.CreateCalls.ShouldBe(0);
    }

    [Fact]
    public async Task Subscribe_BindsQueueAndReusesSingleConsumerForSameHandler()
    {
        await using var h = new Harness();
        Func<DistributedEventMessage, CancellationToken, Task<DeliveryAction>> handler = (message, ct) => Task.FromResult(DeliveryAction.Acknowledge);

        await h.Transport.SubscribeAsync(EventName, handler);
        await h.Transport.SubscribeAsync(EventName + ".second", handler);

        var channel = h.Connection.ConsumeChannel;
        channel.ConsumerCalls.ShouldBe(1);
        channel.ConsumedQueue.ShouldBe("tests.events.queue");
        channel.PrefetchCount.ShouldBe(7);
        channel.Bindings.Length.ShouldBe(2);
        channel.Bindings[0].ShouldBe(("tests.events.queue", "tests.events", EventName));
        channel.Bindings[1].ShouldBe(("tests.events.queue", "tests.events", EventName + ".second"));
        await Should.ThrowAsync<InvalidOperationException>(() => h.Transport.SubscribeAsync("tests.other", (m, c) => Task.FromResult(DeliveryAction.Acknowledge)));
        channel.Bindings.Length.ShouldBe(2);
    }

    [Fact]
    public async Task Subscribe_ValidatesArgumentsBeforeConnecting()
    {
        await using var h = new Harness();
        Func<DistributedEventMessage, CancellationToken, Task<DeliveryAction>> handler = (m, c) => Task.FromResult(DeliveryAction.Acknowledge);
        await Should.ThrowAsync<ArgumentException>(() => h.Transport.SubscribeAsync("", handler));
        await Should.ThrowAsync<ArgumentException>(() => h.Transport.SubscribeAsync("  ", handler));
        await Should.ThrowAsync<ArgumentException>(() => h.Transport.SubscribeAsync(new string('é', 128), handler));
        await Should.ThrowAsync<ArgumentNullException>(() => h.Transport.SubscribeAsync(EventName, null!));
        h.Factory.CreateCalls.ShouldBe(0);
    }

    [Fact]
    public async Task Subscribe_RetriesConsumerStartAfterFailure()
    {
        await using var h = new Harness();
        h.Factory.OnConnectionCreated = connection => connection.ConsumeChannel.FailNext("Consume", new IOException("consume failed"));
        Func<DistributedEventMessage, CancellationToken, Task<DeliveryAction>> first = (m, c) => Task.FromResult(DeliveryAction.Acknowledge);
        var secondCalls = 0;
        Func<DistributedEventMessage, CancellationToken, Task<DeliveryAction>> second = (m, c) =>
        {
            secondCalls++;
            return Task.FromResult(DeliveryAction.DeadLetter);
        };

        await Should.ThrowAsync<IOException>(() => h.Transport.SubscribeAsync(EventName, first));
        await h.Transport.SubscribeAsync(EventName, second);

        var channel = h.Connection.ConsumeChannel;
        channel.ConsumerCalls.ShouldBe(2);
        channel.Bindings.Length.ShouldBe(2);
        channel.Bindings[0].ShouldBe(("tests.events.queue", "tests.events", EventName));
        channel.Bindings[1].ShouldBe(("tests.events.queue", "tests.events", EventName));
        await channel.DeliverAsync(Delivery(10));
        secondCalls.ShouldBe(1);
        channel.Settlements.ShouldBe(new[] { (10UL, false, false) });
    }

    [Fact]
    public async Task Delivery_AcknowledgesSuccessfulHandlerAndPreservesEnvelope()
    {
        await using var h = new Harness();
        var source = CreateMessage();
        var body = SerializeEnvelope(source);
        var received = new List<DistributedEventMessage>();
        CancellationToken seenToken = default;
        await h.Transport.SubscribeAsync(EventName, (message, ct) =>
        {
            received.Add(message);
            seenToken = ct;
            return Task.FromResult(DeliveryAction.Acknowledge);
        });
        using var cts = new CancellationTokenSource();

        await h.Connection.ConsumeChannel.DeliverAsync(new RabbitMqDelivery
        {
            Body = body,
            RoutingKey = EventName,
            DeliveryTag = 42,
            Redelivered = true
        }, cts.Token);

        var delivered = received.ShouldHaveSingleItem();
        delivered.EventName.ShouldBe(source.EventName);
        delivered.Payload.GetProperty("orderId").GetString().ShouldBe("A-42");
        delivered.Payload.GetProperty("total").GetDecimal().ShouldBe(12.50m);
        delivered.MessageId.ShouldBe(source.MessageId);
        delivered.OccurredAt.ShouldBe(source.OccurredAt);
        delivered.DeliveryAttempt.ShouldBe(source.DeliveryAttempt);
        seenToken.ShouldBe(cts.Token);
        h.Connection.ConsumeChannel.Settlements.ShouldBe(new[] { (42UL, true, false) });
    }

    [Fact]
    public async Task Delivery_DeadLettersWhenHandlerReturnsDeadLetter()
    {
        await using var h = new Harness();
        await h.Transport.SubscribeAsync(EventName, (m, c) => Task.FromResult(DeliveryAction.DeadLetter));
        await h.Connection.ConsumeChannel.DeliverAsync(Delivery(77));
        h.Connection.ConsumeChannel.Settlements.ShouldBe(new[] { (77UL, false, false) });
    }

    [Fact]
    public async Task Delivery_RequeuesAndLogsWhenHandlerThrows()
    {
        await using var h = new Harness();
        var expected = new InvalidOperationException("handler failed");
        await h.Transport.SubscribeAsync(EventName, (m, c) => throw expected);

        await h.Connection.ConsumeChannel.DeliverAsync(Delivery(78));

        h.Connection.ConsumeChannel.Settlements.ShouldBe(new[] { (78UL, false, true) });
        var entry = h.Logger.Entries.ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Error);
        entry.Exception.ShouldBeSameAs(expected);
    }

    [Fact]
    public async Task Delivery_CancellationLeavesMessageUnsettledOnlyWhenCallbackWasCanceled()
    {
        await using var h = new Harness();
        var throwCancellation = true;
        await h.Transport.SubscribeAsync(EventName, (m, c) =>
        {
            if (throwCancellation) throw new OperationCanceledException(c);
            return Task.FromResult(DeliveryAction.Acknowledge);
        });
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await h.Connection.ConsumeChannel.DeliverAsync(Delivery(79), cts.Token);
        h.Connection.ConsumeChannel.Settlements.ShouldBeEmpty();

        throwCancellation = false;
        await h.Connection.ConsumeChannel.DeliverAsync(Delivery(80));
        h.Connection.ConsumeChannel.Settlements.ShouldBe(new[] { (80UL, true, false) });
    }

    [Fact]
    public async Task Delivery_NonCanceledOperationCanceledExceptionIsTreatedAsHandlerFailure()
    {
        await using var h = new Harness();
        await h.Transport.SubscribeAsync(EventName, (m, c) => throw new OperationCanceledException("timeout"));

        await h.Connection.ConsumeChannel.DeliverAsync(Delivery(81));

        h.Connection.ConsumeChannel.Settlements.ShouldBe(new[] { (81UL, false, true) });
        h.Logger.Entries.ShouldHaveSingleItem().Level.ShouldBe(LogLevel.Error);
    }

    [Fact]
    public async Task Delivery_RejectsMalformedEnvelopesWithoutInvokingHandler()
    {
        await using var h = new Harness();
        var handlerCalls = 0;
        await h.Transport.SubscribeAsync(EventName, (m, c) =>
        {
            handlerCalls++;
            return Task.FromResult(DeliveryAction.Acknowledge);
        });
        var id = Guid.NewGuid();
        var occurredAt = DateTimeOffset.UtcNow;
        var payload = new { orderId = "A-42" };
        var bodies = new byte[][]
        {
            Encoding.UTF8.GetBytes("not json"),
            Encoding.UTF8.GetBytes("null"),
            Serialize(new { version = 2, eventName = EventName, payload, messageId = id, occurredAt, deliveryAttempt = 1 }),
            Serialize(new { version = "wrong-type", eventName = EventName, payload, messageId = id, occurredAt, deliveryAttempt = 1 }),
            Serialize(new { version = 1, eventName = "", payload, messageId = id, occurredAt, deliveryAttempt = 1 }),
            Serialize(new { version = 1, eventName = "tests.other", payload, messageId = id, occurredAt, deliveryAttempt = 1 }),
            Serialize(new { version = 1, eventName = EventName, messageId = id, occurredAt, deliveryAttempt = 1 }),
            Serialize(new { version = 1, eventName = EventName, payload, messageId = Guid.Empty, occurredAt, deliveryAttempt = 1 }),
            Serialize(new { version = 1, eventName = EventName, payload, messageId = id, occurredAt, deliveryAttempt = 0 })
        };

        for (var i = 0; i < bodies.Length; i++)
        {
            await h.Connection.ConsumeChannel.DeliverAsync(new RabbitMqDelivery
            {
                Body = bodies[i],
                RoutingKey = EventName,
                DeliveryTag = (ulong)(i + 1),
                Redelivered = false
            });
        }

        handlerCalls.ShouldBe(0);
        h.Connection.ConsumeChannel.Settlements.ShouldBe(Enumerable.Range(1, bodies.Length).Select(i => ((ulong)i, false, false)));
        h.Logger.Entries.Length.ShouldBe(bodies.Length);
        h.Logger.Entries.ShouldAllBe(entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task Delivery_LogsSettlementFailuresWithoutEscaping()
    {
        await using var h = new Harness();
        await h.Transport.SubscribeAsync(EventName, (m, c) => Task.FromResult(DeliveryAction.Acknowledge));
        var channel = h.Connection.ConsumeChannel;
        var ackFailure = new IOException("ack failed");
        var nackFailure = new IOException("nack failed");
        channel.FailNext("Ack", ackFailure);
        channel.FailNext("Nack", nackFailure);

        await channel.DeliverAsync(Delivery(90));
        await channel.DeliverAsync(new RabbitMqDelivery { Body = Encoding.UTF8.GetBytes("broken"), RoutingKey = EventName, DeliveryTag = 91, Redelivered = false });

        channel.Settlements.ShouldBeEmpty();
        h.Logger.Entries.Length.ShouldBe(3);
        h.Logger.Entries.ShouldAllBe(entry => entry.Level == LogLevel.Warning);
        h.Logger.Entries[0].Exception.ShouldBeSameAs(ackFailure);
        h.Logger.Entries[1].Exception.ShouldBeNull();
        h.Logger.Entries[2].Exception.ShouldBeSameAs(nackFailure);
    }

    [Fact]
    public async Task Dispose_WithoutInitializationIsIdempotentAndDoesNotConnect()
    {
        var h = new Harness();
        await h.Transport.DisposeAsync();
        await h.Transport.DisposeAsync();
        h.Factory.CreateCalls.ShouldBe(0);
    }

    [Fact]
    public async Task Dispose_CancelsConsumerAndReleasesChannelsConnectionAndPendingWork()
    {
        var h = new Harness();
        var publish = CreateMessage();
        await h.Transport.PublishAsync(publish);
        await h.Transport.SubscribeAsync(EventName, (m, c) => Task.FromResult(DeliveryAction.Acknowledge));
        var connection = h.Connection;
        var cancelFailure = new IOException("cancel failed");
        connection.ConsumeChannel.FailNext("CancelConsumer", cancelFailure);

        await h.Transport.DisposeAsync();
        await h.Transport.DisposeAsync();

        connection.ConsumeChannel.CanceledConsumers.ShouldBe(new[] { "consumer-tag" });
        connection.ConsumeChannel.DisposeCalls.ShouldBe(1);
        connection.PublishChannel.DisposeCalls.ShouldBe(1);
        connection.DisposeCalls.ShouldBe(1);
        h.Logger.Entries.ShouldHaveSingleItem().Exception.ShouldBeSameAs(cancelFailure);
        await Should.ThrowAsync<ObjectDisposedException>(() => h.Transport.PublishAsync(CreateMessage()));
        await Should.ThrowAsync<ObjectDisposedException>(() => h.Transport.SubscribeAsync(EventName, (m, c) => Task.FromResult(DeliveryAction.Acknowledge)));
    }

    [Fact]
    public async Task Dispose_WithoutConsumerSkipsCancellationAndStillDisposesResources()
    {
        var h = new Harness();
        await h.Transport.PublishAsync(CreateMessage());
        var connection = h.Connection;

        await h.Transport.DisposeAsync();

        connection.ConsumeChannel.CanceledConsumers.ShouldBeEmpty();
        connection.ConsumeChannel.DisposeCalls.ShouldBe(1);
        connection.PublishChannel.DisposeCalls.ShouldBe(1);
        connection.DisposeCalls.ShouldBe(1);
        h.Logger.Entries.ShouldBeEmpty();
    }

    private static RabbitMqDelivery Delivery(ulong tag) => new()
    {
        Body = SerializeEnvelope(CreateMessage()),
        RoutingKey = EventName,
        DeliveryTag = tag,
        Redelivered = false
    };
}
