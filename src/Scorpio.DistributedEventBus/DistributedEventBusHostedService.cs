using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Scorpio.DistributedEventBus;

internal sealed class DistributedEventBusHostedService : IHostedService
{
    private readonly DefaultDistributedEventBus _bus;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IReadOnlyList<DistributedEventHandlerRegistration> _registrations;

    public DistributedEventBusHostedService(
        DefaultDistributedEventBus bus,
        IServiceScopeFactory scopeFactory,
        IEnumerable<DistributedEventHandlerRegistration> registrations)
    {
        _bus = bus ?? throw new ArgumentNullException(nameof(bus));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _registrations = (registrations ?? throw new ArgumentNullException(nameof(registrations))).ToList();
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var registration in _registrations)
        {
            var eventName = DistributedEventNames.GetEventName(registration.EventType);
            var invoker = registration.CreateInvoker(_scopeFactory);
            await _bus.SubscribeCoreAsync(eventName, registration.EventType, invoker, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => _bus.DisposeAsync().AsTask();
}
