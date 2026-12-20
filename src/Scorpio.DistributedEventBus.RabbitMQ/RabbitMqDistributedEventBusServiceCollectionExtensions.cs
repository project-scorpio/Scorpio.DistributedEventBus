using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

using Scorpio.DistributedEventBus;
using Scorpio.DistributedEventBus.RabbitMQ;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Dependency injection registrations for the RabbitMQ distributed event transport.
/// </summary>
public static class RabbitMqDistributedEventBusServiceCollectionExtensions
{
    /// <summary>
    /// Adds the RabbitMQ transport to a configured distributed event bus builder.
    /// </summary>
    public static IDistributedEventBusBuilder AddRabbitMq(
        this IDistributedEventBusBuilder builder,
        Action<RabbitMqOptions>? configure = null)
    {
        if (builder == null)
        {
            throw new ArgumentNullException(nameof(builder));
        }

        var services = builder.Services ?? throw new ArgumentException("The event bus builder has no service collection.", nameof(builder));
        var options = new RabbitMqOptions();
        configure?.Invoke(options);
        options.Validate();

        services.TryAddSingleton(options);
        services.TryAddSingleton<IRabbitMqConnectionFactory>(
            provider => new RabbitMqConnectionFactoryAdapter(provider.GetRequiredService<RabbitMqOptions>()));
        services.TryAddSingleton<IDistributedEventTransport>(provider => new RabbitMqEventTransport(
            provider.GetRequiredService<RabbitMqOptions>(),
            provider.GetRequiredService<IRabbitMqConnectionFactory>(),
            provider.GetRequiredService<ILogger<RabbitMqEventTransport>>()));
        return builder;
    }

    /// <summary>
    /// Registers the distributed event bus together with its RabbitMQ transport.
    /// </summary>
    public static IDistributedEventBusBuilder AddScorpioDistributedEventBusRabbitMq(
        this IServiceCollection services,
        Action<DistributedEventBusOptions>? configureBus = null,
        Action<RabbitMqOptions>? configureRabbitMq = null)
    {
        if (services == null)
        {
            throw new ArgumentNullException(nameof(services));
        }

        return services.AddScorpioDistributedEventBus(configureBus).AddRabbitMq(configureRabbitMq);
    }
}
