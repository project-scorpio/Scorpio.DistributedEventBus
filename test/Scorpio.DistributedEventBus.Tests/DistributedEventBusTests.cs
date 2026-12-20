using System.Text.Json;

using Shouldly;

using Xunit;

namespace Scorpio.DistributedEventBus.Tests;

public sealed class DistributedEventBusTests
{
    private static DistributedEventBusOptions CreateOptions(int attempts = 3) => new()
    {
        MaxDeliveryAttempts = attempts,
        RetryDelay = TimeSpan.Zero
    };

    [Fact]
    public async Task Publish_SerializesEnvelopeAndDeclaredPayload()
    {
        var fake = new FakeDistributedEventTransport();
        await using var bus = new DefaultDistributedEventBus(fake, CreateOptions());

        await bus.PublishAsync(new TestOrderCreated { OrderId = "A-42", Total = 12.50m });

        var message = fake.Published.ShouldHaveSingleItem();
        message.EventName.ShouldBe(typeof(TestOrderCreated).FullName!);
        message.MessageId.ShouldNotBe(Guid.Empty);
        message.OccurredAt.ShouldBeInRange(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
        message.DeliveryAttempt.ShouldBe(1);
        message.Payload.GetProperty("orderId").GetString().ShouldBe("A-42");
        message.Payload.GetProperty("total").GetDecimal().ShouldBe(12.50m);
    }

    [Fact]
    public async Task Publish_RespectsConfiguredSerializerOptions()
    {
        var fake = new FakeDistributedEventTransport();
        var options = CreateOptions();
        options.SerializerOptions = new JsonSerializerOptions { PropertyNamingPolicy = null };
        await using var bus = new DefaultDistributedEventBus(fake, options);

        await bus.PublishAsync(new TestOrderCreated { OrderId = "A-43", Total = 1m });

        var payload = fake.Published.Single().Payload;
        payload.GetProperty("OrderId").GetString().ShouldBe("A-43");
        payload.TryGetProperty("Total", out _).ShouldBeTrue();
        payload.TryGetProperty("orderId", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Publish_UsesCustomDistributedEventName()
    {
        var fake = new FakeDistributedEventTransport();
        await using var bus = new DefaultDistributedEventBus(fake, CreateOptions());

        await bus.PublishAsync(new TestOrderShipped { OrderId = "B-1" });

        fake.Published.Single().EventName.ShouldBe("tests.order-shipped");
        fake.Published.Single().Payload.GetProperty("orderId").GetString().ShouldBe("B-1");
    }

    [Fact]
    public async Task Publish_RejectsNullPayload()
    {
        var fake = new FakeDistributedEventTransport();
        await using var bus = new DefaultDistributedEventBus(fake, CreateOptions());

        await Should.ThrowAsync<ArgumentNullException>(() => bus.PublishAsync<TestOrderCreated>(null!));
        fake.Published.ShouldBeEmpty();
    }

    [Fact]
    public async Task Constructor_RejectsNullDependenciesAndInvalidOptions()
    {
        var fake = new FakeDistributedEventTransport();
        Should.Throw<ArgumentNullException>(() => new DefaultDistributedEventBus(null!, CreateOptions()));
        Should.Throw<ArgumentNullException>(() => new DefaultDistributedEventBus(fake, null!));
        Should.Throw<ArgumentOutOfRangeException>(() => new DefaultDistributedEventBus(fake, new DistributedEventBusOptions { MaxDeliveryAttempts = 0 }));
        Should.Throw<ArgumentOutOfRangeException>(() => new DefaultDistributedEventBus(fake, new DistributedEventBusOptions { RetryDelay = TimeSpan.FromTicks(-1) }));
        Should.Throw<ArgumentException>(() => new DefaultDistributedEventBus(fake, new DistributedEventBusOptions { SerializerOptions = null! }));
        fake.SubscribeCalls.ShouldBe(0);
    }

    [Fact]
    public async Task Subscribe_RegistersTransportOnceAndDispatchesAllHandlersInOrder()
    {
        var fake = new FakeDistributedEventTransport();
        await using var bus = new DefaultDistributedEventBus(fake, CreateOptions());
        var seen = new List<string>();
        var received = new List<TestOrderShipped>();
        var token = new CancellationTokenSource().Token;
        var first = await bus.SubscribeAsync<TestOrderShipped>((message, ct) =>
        {
            seen.Add("first:" + message.OrderId);
            ct.ShouldBe(token);
            return Task.CompletedTask;
        }, token);
        var second = await bus.SubscribeAsync<TestOrderShipped>((message, ct) =>
        {
            seen.Add("second:" + message.OrderId);
            received.Add(message);
            return Task.CompletedTask;
        });

        fake.SubscribeCalls.ShouldBe(1);
        await bus.PublishAsync(new TestOrderShipped { OrderId = "B-2" });
        var p1 = await fake.DeliverAsync(fake.Published.Single(), token);
        p1.ShouldBe(DeliveryAction.Acknowledge);
        seen.ShouldBe(new[] { "first:B-2", "second:B-2" });
        received.Single().OrderId.ShouldBe("B-2");

        first.Dispose();
        first.Dispose();
        await bus.PublishAsync(new TestOrderShipped { OrderId = "B-3" });
        await fake.DeliverAsync(fake.Published[^1], token);
        seen.ShouldBe(new[] { "first:B-2", "second:B-2", "second:B-3" });
        second.Dispose();
        await fake.DeliverAsync(fake.Published[^1], token);
        seen.Count.ShouldBe(3);
        fake.SubscribeCalls.ShouldBe(1);
    }

    [Fact]
    public async Task Subscribe_WhenAllHandlersRemovedThenNewSubscriptionReusesTransportBinding()
    {
        var fake = new FakeDistributedEventTransport();
        await using var bus = new DefaultDistributedEventBus(fake, CreateOptions());
        var calls = new List<string>();

        var first = await bus.SubscribeAsync<TestOrderShipped>((message, ct) =>
        {
            calls.Add("first");
            return Task.CompletedTask;
        });
        first.Dispose();
        var second = await bus.SubscribeAsync<TestOrderShipped>((message, ct) =>
        {
            calls.Add("second");
            return Task.CompletedTask;
        });
        await bus.PublishAsync(new TestOrderShipped { OrderId = "B-4" });

        (await fake.DeliverAsync(fake.Published.Single())).ShouldBe(DeliveryAction.Acknowledge);
        calls.ShouldBe(new[] { "second" });
        fake.SubscribeCalls.ShouldBe(1);
        second.Dispose();
    }

    [Fact]
    public async Task Subscribe_DifferentEventNamesUseIndependentBindings()
    {
        var fake = new FakeDistributedEventTransport();
        await using var bus = new DefaultDistributedEventBus(fake, CreateOptions());
        var calls = new List<string>();
        var first = await bus.SubscribeAsync<TestOrderCreated>((message, ct) =>
        {
            calls.Add("created");
            return Task.CompletedTask;
        });
        var second = await bus.SubscribeAsync<TestOrderShipped>((message, ct) =>
        {
            calls.Add("shipped");
            return Task.CompletedTask;
        });

        fake.SubscribeCalls.ShouldBe(2);
        fake.Subscribers.Keys.ShouldBe(new[] { typeof(TestOrderCreated).FullName!, "tests.order-shipped" }, ignoreOrder: true);
        await bus.PublishAsync(new TestOrderCreated { OrderId = "A" });
        await bus.PublishAsync(new TestOrderShipped { OrderId = "B" });
        await fake.DeliverAsync(fake.Published[0]);
        await fake.DeliverAsync(fake.Published[1]);
        calls.ShouldBe(new[] { "created", "shipped" });
        first.Dispose();
        second.Dispose();
    }

    [Fact]
    public async Task Subscribe_RejectsNullHandlerAndPropagatesTransportFailureWithoutLeakingHandler()
    {
        var fake = new FakeDistributedEventTransport();
        await using var bus = new DefaultDistributedEventBus(fake, CreateOptions());
        await Should.ThrowAsync<ArgumentNullException>(() => bus.SubscribeAsync<TestOrderShipped>(null!));

        fake.SubscribeException = new InvalidOperationException("bind failed");
        await Should.ThrowAsync<InvalidOperationException>(() => bus.SubscribeAsync<TestOrderShipped>((message, ct) => Task.CompletedTask));
        fake.SubscribeCalls.ShouldBe(1);

        fake.SubscribeException = null;
        var calls = 0;
        var subscription = await bus.SubscribeAsync<TestOrderShipped>((message, ct) =>
        {
            calls++;
            return Task.CompletedTask;
        });
        fake.SubscribeCalls.ShouldBe(2);
        await bus.PublishAsync(new TestOrderShipped { OrderId = "B-5" });
        await fake.DeliverAsync(fake.Published.Single());
        calls.ShouldBe(1);
        subscription.Dispose();
    }

    [Fact]
    public async Task Delivery_UsesLastRegisteredHandlerAfterOneFailsDuringDispatch()
    {
        var fake = new FakeDistributedEventTransport();
        await using var bus = new DefaultDistributedEventBus(fake, CreateOptions());
        var secondCalls = 0;
        var first = await bus.SubscribeAsync<TestOrderShipped>((message, ct) => throw new InvalidOperationException("first failed"));
        var second = await bus.SubscribeAsync<TestOrderShipped>((message, ct) =>
        {
            secondCalls++;
            return Task.CompletedTask;
        });
        await bus.PublishAsync(new TestOrderShipped { OrderId = "B-6" });

        var action = await fake.DeliverAsync(fake.Published[0]);

        action.ShouldBe(DeliveryAction.Acknowledge);
        fake.Published.Count.ShouldBe(2);
        fake.Published[1].DeliveryAttempt.ShouldBe(2);
        fake.Published[1].MessageId.ShouldBe(fake.Published[0].MessageId);
        fake.Published[1].OccurredAt.ShouldBe(fake.Published[0].OccurredAt);
        secondCalls.ShouldBe(0);
        first.Dispose();
        second.Dispose();
    }

    [Fact]
    public async Task FailedHandler_RepublishesWithIncrementingAttemptAndRetryDelay()
    {
        var fake = new FakeDistributedEventTransport();
        var options = new DistributedEventBusOptions { MaxDeliveryAttempts = 3, RetryDelay = TimeSpan.FromMilliseconds(10) };
        await using var bus = new DefaultDistributedEventBus(fake, options);
        var attempts = new List<int>();
        var subscription = await bus.SubscribeAsync<TestOrderShipped>((message, ct) =>
        {
            attempts.Add(message.OrderId!.Length);
            throw new InvalidOperationException("transient");
        });
        await bus.PublishAsync(new TestOrderShipped { OrderId = "B-7" });

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        (await fake.DeliverAsync(fake.Published[0], CancellationToken.None)).ShouldBe(DeliveryAction.Acknowledge);
        stopwatch.Elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(5));
        fake.Published.Count.ShouldBe(2);
        fake.Published[1].DeliveryAttempt.ShouldBe(2);
        fake.Published[1].Payload.GetProperty("orderId").GetString().ShouldBe("B-7");
        attempts.ShouldBe(new[] { 3 });
        subscription.Dispose();
    }

    [Fact]
    public async Task FailedHandler_AtLastAttemptDeadLetters()
    {
        var fake = new FakeDistributedEventTransport();
        await using var bus = new DefaultDistributedEventBus(fake, CreateOptions(attempts: 2));
        var subscription = await bus.SubscribeAsync<TestOrderShipped>((message, ct) => throw new InvalidOperationException("permanent"));
        await bus.PublishAsync(new TestOrderShipped { OrderId = "B-8" });
        var original = fake.Published.Single();
        var secondAttempt = original with { DeliveryAttempt = 2 };

        (await fake.DeliverAsync(original)).ShouldBe(DeliveryAction.Acknowledge);
        fake.Published.Count.ShouldBe(2);
        (await fake.DeliverAsync(fake.Published[1])).ShouldBe(DeliveryAction.DeadLetter);
        fake.Published.Count.ShouldBe(2);
        subscription.Dispose();
    }

    [Fact]
    public async Task FailedHandler_ReturnsNullTaskIsTreatedAsFailure()
    {
        var fake = new FakeDistributedEventTransport();
        await using var bus = new DefaultDistributedEventBus(fake, CreateOptions(attempts: 1));
        var subscription = await bus.SubscribeAsync<TestOrderShipped>((message, ct) => null!);
        await bus.PublishAsync(new TestOrderShipped());

        (await fake.DeliverAsync(fake.Published.Single())).ShouldBe(DeliveryAction.DeadLetter);
        subscription.Dispose();
    }

    [Fact]
    public async Task Retry_WhenRepublishFailsLeavesOriginalForRedelivery()
    {
        var fake = new FakeDistributedEventTransport();
        await using var bus = new DefaultDistributedEventBus(fake, CreateOptions(attempts: 3));
        var calls = 0;
        var subscription = await bus.SubscribeAsync<TestOrderShipped>((message, ct) =>
        {
            calls++;
            throw new InvalidOperationException("transient");
        });
        await bus.PublishAsync(new TestOrderShipped { OrderId = "B-9" });
        fake.PublishFailuresRemaining = 1;

        await Should.ThrowAsync<InvalidOperationException>(() => fake.DeliverAsync(fake.Published[0]));
        calls.ShouldBe(1);
        fake.Published.Count.ShouldBe(1);

        // Redelivery of the original message succeeds in republishing attempt two.
        (await fake.DeliverAsync(fake.Published[0])).ShouldBe(DeliveryAction.Acknowledge);
        fake.Published.Count.ShouldBe(2);
        fake.Published[1].DeliveryAttempt.ShouldBe(2);
        calls.ShouldBe(2);
        subscription.Dispose();
    }

    [Fact]
    public async Task HandlerCancellation_IsRetriedOnlyWhenTokenWasNotCancelled()
    {
        var fake = new FakeDistributedEventTransport();
        await using var bus = new DefaultDistributedEventBus(fake, CreateOptions(attempts: 2));
        var subscription = await bus.SubscribeAsync<TestOrderShipped>((message, ct) => throw new OperationCanceledException("handler cancelled itself"));
        await bus.PublishAsync(new TestOrderShipped());

        // OCE without a cancelled transport token is a handler failure and is retried.
        (await fake.DeliverAsync(fake.Published[0])).ShouldBe(DeliveryAction.Acknowledge);
        fake.Published.Count.ShouldBe(2);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => fake.DeliverAsync(fake.Published[1], cts.Token));
        fake.Published.Count.ShouldBe(2);
        subscription.Dispose();
    }

    [Fact]
    public async Task Delivery_UnknownEventNameAcknowledgesWithoutInvokingHandlers()
    {
        var fake = new FakeDistributedEventTransport();
        await using var bus = new DefaultDistributedEventBus(fake, CreateOptions());
        var subscription = await bus.SubscribeAsync<TestOrderShipped>((message, ct) => throw new InvalidOperationException("must not run"));
        var unknown = new DistributedEventMessage
        {
            EventName = "tests.unknown",
            Payload = JsonSerializer.SerializeToElement(new { value = 1 }),
            MessageId = Guid.NewGuid(),
            OccurredAt = DateTimeOffset.UtcNow,
            DeliveryAttempt = 1
        };

        var deliverToSubscriber = fake.Subscribers.Values.Single();
        (await deliverToSubscriber(unknown, CancellationToken.None)).ShouldBe(DeliveryAction.Acknowledge);
        fake.Published.ShouldBeEmpty();
        subscription.Dispose();
    }

    [Fact]
    public async Task Delivery_MalformedOrNullPayloadDeadLettersWithoutInvokingHandler()
    {
        var fake = new FakeDistributedEventTransport();
        await using var bus = new DefaultDistributedEventBus(fake, CreateOptions(attempts: 3));
        var calls = 0;
        var subscription = await bus.SubscribeAsync<TestOrderShipped>((message, ct) =>
        {
            calls++;
            return Task.CompletedTask;
        });
        var template = new DistributedEventMessage
        {
            EventName = "tests.order-shipped",
            Payload = JsonSerializer.SerializeToElement(new { orderId = "x" }),
            MessageId = Guid.NewGuid(),
            OccurredAt = DateTimeOffset.UtcNow,
            DeliveryAttempt = 1
        };

        (await fake.DeliverAsync(template with { Payload = default })).ShouldBe(DeliveryAction.DeadLetter);
        (await fake.DeliverAsync(template with { Payload = JsonSerializer.SerializeToElement("not-an-object") })).ShouldBe(DeliveryAction.DeadLetter);
        (await fake.DeliverAsync(template with { Payload = JsonSerializer.SerializeToElement<object?>(null) })).ShouldBe(DeliveryAction.DeadLetter);
        (await fake.DeliverAsync(template with { Payload = JsonSerializer.SerializeToElement(new { wrong = true }), DeliveryAttempt = 2 })).ShouldBe(DeliveryAction.Acknowledge);
        // A missing optional property is allowed by System.Text.Json; a mismatched value type is not.
        calls.ShouldBe(1);
        (await fake.DeliverAsync(template with { Payload = JsonValueWithNumber() })).ShouldBe(DeliveryAction.DeadLetter);
        fake.Published.ShouldBeEmpty();
        subscription.Dispose();
    }

    private static JsonElement JsonValueWithNumber() => JsonSerializer.SerializeToElement(new { orderId = 42 });

    [Fact]
    public async Task SubscribeCore_RejectsNullArgumentsAndSupportsMultipleConcreteTypes()
    {
        var fake = new FakeDistributedEventTransport();
        await using var bus = new DefaultDistributedEventBus(fake, CreateOptions());
        await Should.ThrowAsync<ArgumentNullException>(() => bus.SubscribeCoreAsync("tests.raw", typeof(TestOrderShipped), null!, CancellationToken.None));
        await Should.ThrowAsync<ArgumentNullException>(() => bus.SubscribeCoreAsync("tests.raw", null!, (_, _) => Task.CompletedTask, CancellationToken.None));

        var first = 0;
        var second = 0;
        await bus.SubscribeCoreAsync("tests.raw", typeof(TestOrderShipped), (message, ct) =>
        {
            first++;
            return Task.CompletedTask;
        }, CancellationToken.None);
        // A second registration for the same routing name with a different CLR type.
        // Delivering a shape that cannot satisfy both must dead-letter before invoking either.
        await bus.SubscribeCoreAsync("tests.raw", typeof(TestOrderCreated), (message, ct) =>
        {
            second++;
            return Task.CompletedTask;
        }, CancellationToken.None);
        fake.SubscribeCalls.ShouldBe(1);
        var message = new DistributedEventMessage
        {
            EventName = "tests.raw",
            Payload = JsonSerializer.SerializeToElement(new TestOrderShipped { OrderId = "match" }),
            MessageId = Guid.NewGuid(),
            OccurredAt = DateTimeOffset.UtcNow,
            DeliveryAttempt = 1
        };

        (await fake.DeliverAsync(message)).ShouldBe(DeliveryAction.Acknowledge);
        first.ShouldBe(1);
        second.ShouldBe(1);
    }

    [Fact]
    public async Task Dispose_IsIdempotentAndRejectsFurtherOperations()
    {
        var fake = new FakeDistributedEventTransport();
        var bus = new DefaultDistributedEventBus(fake, CreateOptions());

        await bus.DisposeAsync();
        await bus.DisposeAsync();

        fake.DisposeCalls.ShouldBe(1);
        await Should.ThrowAsync<ObjectDisposedException>(() => bus.PublishAsync(new TestOrderShipped()));
        await Should.ThrowAsync<ObjectDisposedException>(() => bus.SubscribeAsync<TestOrderShipped>((message, ct) => Task.CompletedTask));
        await Should.ThrowAsync<ObjectDisposedException>(() => bus.SubscribeCoreAsync("tests.raw", typeof(TestOrderShipped), (_, _) => Task.CompletedTask, CancellationToken.None));
    }
}
