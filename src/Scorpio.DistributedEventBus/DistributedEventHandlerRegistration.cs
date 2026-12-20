using Microsoft.Extensions.DependencyInjection;

namespace Scorpio.DistributedEventBus;

internal delegate Task DistributedEventHandlerInvoker(object eventData, CancellationToken cancellationToken);

internal abstract class DistributedEventHandlerRegistration
{
    public abstract Type EventType { get; }

    public abstract DistributedEventHandlerInvoker CreateInvoker(IServiceScopeFactory scopeFactory);
}

internal sealed class DistributedEventHandlerRegistration<TEvent, THandler> : DistributedEventHandlerRegistration
    where TEvent : class
    where THandler : class, IDistributedEventHandler<TEvent>
{
    public override Type EventType => typeof(TEvent);

    public override DistributedEventHandlerInvoker CreateInvoker(IServiceScopeFactory scopeFactory)
    {
        if (scopeFactory == null)
        {
            throw new ArgumentNullException(nameof(scopeFactory));
        }

        return async (eventData, cancellationToken) =>
        {
            using (var scope = scopeFactory.CreateScope())
            {
                var handler = scope.ServiceProvider.GetRequiredService<THandler>();
                await (handler.HandleAsync((TEvent)eventData, cancellationToken)
                    ?? throw new InvalidOperationException(
                        $"Event handler '{typeof(THandler).FullName}' returned a null Task from HandleAsync."))
                    .ConfigureAwait(false);
            }
        };
    }
}
