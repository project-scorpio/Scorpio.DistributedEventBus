using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Shouldly;

using Xunit;

namespace Scorpio.DistributedEventBus.RabbitMQ.Tests;

public sealed class RabbitMqDependencyInjectionTests
{
    private sealed class NullServicesBuilder : IDistributedEventBusBuilder
    {
        public IServiceCollection Services => null!;
    }

    private static ServiceCollection CreateServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILogger<RabbitMqEventTransport>>(new TestLogger<RabbitMqEventTransport>());
        return services;
    }

    [Fact]
    public async Task AddScorpioDistributedEventBusRabbitMq_RegistersWorkingTransportGraphAndOptions()
    {
        var services = CreateServices();

        var builder = services.AddScorpioDistributedEventBusRabbitMq(
            bus => bus.MaxDeliveryAttempts = 9,
            rabbit => {
                rabbit.HostName = "broker.test";
                rabbit.Port = 5673;
                rabbit.VirtualHost = "orders";
                rabbit.ExchangeName = "orders.events";
                rabbit.QueueName = "orders.events.queue";
                rabbit.DeadLetterExchangeName = "orders.events.dlx";
                rabbit.DeadLetterQueueName = "orders.events.dlq";
                rabbit.PrefetchCount = 5;
            });

        builder.Services.ShouldBeSameAs(services);
        await using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<DistributedEventBusOptions>().MaxDeliveryAttempts.ShouldBe(9);
        var options = provider.GetRequiredService<RabbitMqOptions>();
        options.HostName.ShouldBe("broker.test");
        options.Port.ShouldBe(5673);
        options.PrefetchCount.ShouldBe((ushort)5);
        provider.GetRequiredService<IRabbitMqConnectionFactory>().ShouldBeOfType<RabbitMqConnectionFactoryAdapter>();
        provider.GetRequiredService<IDistributedEventTransport>().ShouldBeOfType<RabbitMqEventTransport>();
        provider.GetRequiredService<IDistributedEventBus>().ShouldBeOfType<DefaultDistributedEventBus>();
        provider.GetServices<IHostedService>().ShouldNotBeEmpty();
        provider.GetRequiredService<IDistributedEventBus>().ShouldBeSameAs(provider.GetRequiredService<IDistributedEventBus>());
    }

    [Fact]
    public void AddRabbitMq_RepeatedRegistrationKeepsFirstOptionsAndDescriptors()
    {
        var services = CreateServices();
        var builder = services.AddScorpioDistributedEventBus().AddRabbitMq(o => o.HostName = "first").AddRabbitMq(o => o.HostName = "second");

        builder.Services.ShouldBeSameAs(services);
        services.Count(d => d.ServiceType == typeof(RabbitMqOptions)).ShouldBe(1);
        services.Count(d => d.ServiceType == typeof(IRabbitMqConnectionFactory)).ShouldBe(1);
        services.Count(d => d.ServiceType == typeof(IDistributedEventTransport)).ShouldBe(1);
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<RabbitMqOptions>().HostName.ShouldBe("first");
    }

    [Fact]
    public void AddRabbitMq_RejectsNullAndInvalidRegistrationInputs()
    {
        Should.Throw<ArgumentNullException>(() => RabbitMqDistributedEventBusServiceCollectionExtensions.AddRabbitMq(null!));
        Should.Throw<ArgumentException>(() => new NullServicesBuilder().AddRabbitMq());

        var services = CreateServices();
        var builder = services.AddScorpioDistributedEventBus();
        Should.Throw<ArgumentOutOfRangeException>(() => builder.AddRabbitMq(o => o.PrefetchCount = 0));
        Should.Throw<ArgumentException>(() => builder.AddRabbitMq(o => o.DeadLetterExchangeName = o.ExchangeName));
        builder.Services.Count(d => d.ServiceType == typeof(RabbitMqOptions)).ShouldBe(0);
    }

    [Fact]
    public void AddScorpioDistributedEventBusRabbitMq_RejectsNullServices()
    {
        Should.Throw<ArgumentNullException>(() => RabbitMqDistributedEventBusServiceCollectionExtensions.AddScorpioDistributedEventBusRabbitMq(null!));
    }

    [Fact]
    public void AddScorpioDistributedEventBusRabbitMq_WithoutLoggerFailsWhenTransportIsResolved()
    {
        var services = new ServiceCollection();
        services.AddScorpioDistributedEventBusRabbitMq();
        using var provider = services.BuildServiceProvider();

        Should.Throw<InvalidOperationException>(() => provider.GetRequiredService<IDistributedEventTransport>());
    }
}
