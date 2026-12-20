using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

using Scorpio.DistributedEventBus;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registration surface returned by <see cref="DistributedEventBusServiceCollectionExtensions.AddScorpioDistributedEventBus"/>.
/// Transport packages extend this builder.
/// </summary>
public interface IDistributedEventBusBuilder
{
    IServiceCollection Services { get; }
}

/// <summary>
/// Dependency injection registrations for the transport-independent distributed event bus.
/// </summary>
public static class DistributedEventBusServiceCollectionExtensions
{
    /// <summary>
    /// Registers the application-level bus and its hosted lifecycle. A transport must also be added.
    /// Repeated calls keep the first bus registration and options.
    /// </summary>
    public static IDistributedEventBusBuilder AddScorpioDistributedEventBus(
        this IServiceCollection services,
        Action<DistributedEventBusOptions>? configure = null)
    {
        if (services == null)
        {
            throw new ArgumentNullException(nameof(services));
        }

        var options = new DistributedEventBusOptions();
        configure?.Invoke(options);
        options.Validate();

        services.TryAddSingleton(options);
        services.TryAddSingleton<DefaultDistributedEventBus>();
        services.TryAddSingleton<IDistributedEventBus>(provider => provider.GetRequiredService<DefaultDistributedEventBus>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, DistributedEventBusHostedService>());
        return new DistributedEventBusBuilder(services);
    }

    /// <summary>
    /// Registers an event handler resolved in a fresh dependency injection scope for each delivery.
    /// Repeated calls represent distinct subscriptions.
    /// </summary>
    public static IServiceCollection AddDistributedEventHandler<TEvent, THandler>(
        this IServiceCollection services,
        ServiceLifetime lifetime = ServiceLifetime.Transient)
        where TEvent : class
        where THandler : class, IDistributedEventHandler<TEvent>
    {
        if (services == null)
        {
            throw new ArgumentNullException(nameof(services));
        }

        if (lifetime != ServiceLifetime.Transient
            && lifetime != ServiceLifetime.Scoped
            && lifetime != ServiceLifetime.Singleton)
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime), lifetime, "The handler lifetime must be Transient, Scoped, or Singleton.");
        }

        services.AddSingleton<DistributedEventHandlerRegistration>(new DistributedEventHandlerRegistration<TEvent, THandler>());
        services.Add(new ServiceDescriptor(typeof(THandler), typeof(THandler), lifetime));
        return services;
    }

    private sealed class DistributedEventBusBuilder : IDistributedEventBusBuilder
    {
        public DistributedEventBusBuilder(IServiceCollection services)
        {
            Services = services;
        }

        public IServiceCollection Services { get; }
    }
}
