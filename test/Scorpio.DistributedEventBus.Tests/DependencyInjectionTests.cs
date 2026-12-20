using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Shouldly;

using Xunit;

namespace Scorpio.DistributedEventBus.Tests;

public sealed class DependencyInjectionTests
{
    [Fact]
    public async Task AddScorpioDistributedEventBus_RegistersBuilderAndHostedService()
    {
        var fake = new FakeDistributedEventTransport();
        var services = new ServiceCollection();
        services.AddSingleton<IDistributedEventTransport>(fake);
        var configured = 0;

        var builder = services.AddScorpioDistributedEventBus(options =>
        {
            configured++;
            options.MaxDeliveryAttempts = 5;
        });

        builder.Services.ShouldBeSameAs(services);
        configured.ShouldBe(1);
        services.Count(descriptor => descriptor.ServiceType == typeof(IDistributedEventBus)).ShouldBe(1);
        services.Count(descriptor => descriptor.ServiceType == typeof(DefaultDistributedEventBus)).ShouldBe(1);
        services.Count(descriptor => descriptor.ServiceType == typeof(DistributedEventBusOptions)).ShouldBe(1);
        services.Count(descriptor => descriptor.ServiceType == typeof(IHostedService)).ShouldBe(1);

        await using var provider = services.BuildServiceProvider();
        var concrete = provider.GetRequiredService<DefaultDistributedEventBus>();
        provider.GetRequiredService<IDistributedEventBus>().ShouldBeSameAs(concrete);
        provider.GetRequiredService<DistributedEventBusOptions>().MaxDeliveryAttempts.ShouldBe(5);
        provider.GetServices<IHostedService>().ShouldHaveSingleItem().ShouldBeOfType<DistributedEventBusHostedService>();
    }

    [Fact]
    public void AddScorpioDistributedEventBus_RejectsNullServicesAndInvalidConfiguredOptions()
    {
        Should.Throw<ArgumentNullException>(() => ((IServiceCollection)null!).AddScorpioDistributedEventBus());
        var services = new ServiceCollection();
        Should.Throw<ArgumentOutOfRangeException>(() => services.AddScorpioDistributedEventBus(options => options.MaxDeliveryAttempts = 0));
        Should.Throw<ArgumentOutOfRangeException>(() => services.AddScorpioDistributedEventBus(options => options.RetryDelay = TimeSpan.FromSeconds(-1)));
        Should.Throw<ArgumentException>(() => services.AddScorpioDistributedEventBus(options => options.SerializerOptions = null!));
        services.ShouldBeEmpty();
    }

    [Fact]
    public void AddScorpioDistributedEventBus_DuplicateCallKeepsSingleCoreRegistrations()
    {
        var services = new ServiceCollection();
        services.AddScorpioDistributedEventBus(options => options.MaxDeliveryAttempts = 4);
        services.AddScorpioDistributedEventBus(options => options.MaxDeliveryAttempts = 9);

        services.Count(descriptor => descriptor.ServiceType == typeof(DistributedEventBusOptions)).ShouldBe(1);
        services.Count(descriptor => descriptor.ServiceType == typeof(DefaultDistributedEventBus)).ShouldBe(1);
        services.Count(descriptor => descriptor.ServiceType == typeof(IDistributedEventBus)).ShouldBe(1);
        services.Count(descriptor => descriptor.ServiceType == typeof(IHostedService)).ShouldBe(1);
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<DistributedEventBusOptions>().MaxDeliveryAttempts.ShouldBe(4);
    }

    [Fact]
    public void AddDistributedEventHandler_RejectsNullServicesAndUnsupportedLifetime()
    {
        Should.Throw<ArgumentNullException>(() => ((IServiceCollection)null!).AddDistributedEventHandler<TestOrderShipped, TestHandlerOne>());
        var services = new ServiceCollection();
        Should.Throw<ArgumentOutOfRangeException>(() => services.AddDistributedEventHandler<TestOrderShipped, TestHandlerOne>((ServiceLifetime)42));
        services.ShouldBeEmpty();
    }

    [Fact]
    public async Task AddDistributedEventHandler_InvokerRejectsNullScopeFactoryAndNullReturnedTask()
    {
        var registration = new DistributedEventHandlerRegistration<TestOrderShipped, TestHandlerWithNullTask>();
        registration.EventType.ShouldBe(typeof(TestOrderShipped));
        Should.Throw<ArgumentNullException>(() => registration.CreateInvoker(null!));

        var services = new ServiceCollection();
        services.AddSingleton<IDistributedEventTransport>(new FakeDistributedEventTransport());
        services.AddScorpioDistributedEventBus();
        services.AddDistributedEventHandler<TestOrderShipped, TestHandlerWithNullTask>();
        using var provider = services.BuildServiceProvider();
        var invoker = registration.CreateInvoker(provider.GetRequiredService<IServiceScopeFactory>());

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => invoker(new TestOrderShipped(), CancellationToken.None));
        exception.Message.ShouldContain("returned a null Task");
    }

    [Fact]
    public async Task HostedService_SubscribesRegisteredHandlersInFreshScopesAndStopsBus()
    {
        ScopedTrackedHandler.Reset();
        var fake = new FakeDistributedEventTransport();
        var services = new ServiceCollection();
        services.AddSingleton<IDistributedEventTransport>(fake);
        services.AddScorpioDistributedEventBus()
            .Services.AddScoped<ScopedTestMarker>();
        services.AddDistributedEventHandler<TestOrderShipped, ScopedTrackedHandler>(ServiceLifetime.Scoped);
        await using var provider = services.BuildServiceProvider();

        var hosted = provider.GetServices<IHostedService>().OfType<DistributedEventBusHostedService>().ShouldHaveSingleItem();
        await hosted.StartAsync(CancellationToken.None);
        fake.SubscribeCalls.ShouldBe(1);
        fake.Subscribers.ContainsKey("tests.order-shipped").ShouldBeTrue();
        var bus = provider.GetRequiredService<IDistributedEventBus>();
        await bus.PublishAsync(new TestOrderShipped { OrderId = "scoped" });
        (await fake.DeliverAsync(fake.Published[0])).ShouldBe(DeliveryAction.Acknowledge);
        (await fake.DeliverAsync(fake.Published[0])).ShouldBe(DeliveryAction.Acknowledge);

        ScopedTrackedHandler.Seen.Count.ShouldBe(2);
        ScopedTrackedHandler.Seen.Distinct().Count().ShouldBe(2);
        ScopedTrackedHandler.DisposeCount.ShouldBe(2);

        await hosted.StopAsync(CancellationToken.None);
        fake.DisposeCalls.ShouldBe(1);
        await Should.ThrowAsync<ObjectDisposedException>(() => bus.PublishAsync(new TestOrderShipped()));
    }

    [Fact]
    public async Task HostedService_WithoutRegistrationsStartsWithoutTransportSubscriptionAndDisposesOnStop()
    {
        var fake = new FakeDistributedEventTransport();
        await using var bus = new DefaultDistributedEventBus(fake, new DistributedEventBusOptions());
        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();
        var hosted = new DistributedEventBusHostedService(bus, provider.GetRequiredService<IServiceScopeFactory>(), Array.Empty<DistributedEventHandlerRegistration>());

        await hosted.StartAsync(CancellationToken.None);

        fake.SubscribeCalls.ShouldBe(0);
        await hosted.StopAsync(CancellationToken.None);
        fake.DisposeCalls.ShouldBe(1);
    }

    [Fact]
    public async Task HostedService_RejectsNullDependencies()
    {
        var fake = new FakeDistributedEventTransport();
        await using var bus = new DefaultDistributedEventBus(fake, new DistributedEventBusOptions());
        using var services = new ServiceCollection { }.BuildServiceProvider();
        var scopeFactory = services.GetRequiredService<IServiceScopeFactory>();
        var registrations = Array.Empty<DistributedEventHandlerRegistration>();

        Should.Throw<ArgumentNullException>(() => new DistributedEventBusHostedService(null!, scopeFactory, registrations));
        Should.Throw<ArgumentNullException>(() => new DistributedEventBusHostedService(bus, null!, registrations));
        Should.Throw<ArgumentNullException>(() => new DistributedEventBusHostedService(bus, scopeFactory, null!));
    }
}
