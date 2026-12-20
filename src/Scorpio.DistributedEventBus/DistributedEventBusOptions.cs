using System.Text.Json;

namespace Scorpio.DistributedEventBus;

/// <summary>
/// Application-level dispatch and retry settings shared by all transports.
/// </summary>
public sealed class DistributedEventBusOptions
{
    /// <summary>Total delivery attempts including the initial delivery. The default is three.</summary>
    public int MaxDeliveryAttempts { get; set; } = 3;

    /// <summary>Delay before republishing a failed event. Zero disables the delay.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Serializer settings used for event payloads on both publish and consume.</summary>
    public JsonSerializerOptions SerializerOptions { get; set; } = new(JsonSerializerDefaults.Web);

    internal void Validate()
    {
        if (MaxDeliveryAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxDeliveryAttempts), MaxDeliveryAttempts, "MaxDeliveryAttempts must be at least one.");
        }

        if (RetryDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(RetryDelay), RetryDelay, "RetryDelay must not be negative.");
        }

        if (SerializerOptions == null)
        {
            throw new ArgumentException("SerializerOptions must not be null.", nameof(SerializerOptions));
        }
    }
}
