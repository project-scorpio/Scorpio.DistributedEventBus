using System.Text;

namespace Scorpio.DistributedEventBus;

/// <summary>
/// Assigns a stable routing key to an event type. The name may not exceed the AMQP routing-key limit of 255 bytes.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface | AttributeTargets.Enum, Inherited = false)]
public sealed class DistributedEventNameAttribute : Attribute
{
    public DistributedEventNameAttribute(string name)
    {
        DistributedEventNames.EnsureValid(name, nameof(name));
        Name = name;
    }

    public string Name { get; }
}

/// <summary>
/// Resolves the wire name used for a distributed event type.
/// </summary>
public static class DistributedEventNames
{
    public static string GetEventName<TEvent>()
        where TEvent : class => GetEventName(typeof(TEvent));

    public static string GetEventName(Type eventType)
    {
        if (eventType == null)
        {
            throw new ArgumentNullException(nameof(eventType));
        }

        var name = eventType.GetCustomAttributes(typeof(DistributedEventNameAttribute), inherit: false)
            .Cast<DistributedEventNameAttribute>()
            .SingleOrDefault()
            ?.Name
            ?? eventType.FullName;
        EnsureValid(name, nameof(eventType));
        return name!;
    }

    internal static void EnsureValid(string? name, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("An event name must be a non-empty string.", parameterName);
        }

        if (Encoding.UTF8.GetByteCount(name!) > 255)
        {
            throw new ArgumentException("An event name may not exceed 255 UTF-8 bytes.", parameterName);
        }
    }
}
