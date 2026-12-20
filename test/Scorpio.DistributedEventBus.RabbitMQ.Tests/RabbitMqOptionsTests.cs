using Shouldly;
using Xunit;

namespace Scorpio.DistributedEventBus.RabbitMQ.Tests;

public sealed class RabbitMqOptionsTests
{
    [Fact]
    public void Defaults_AreValidAndMatchDocumentedLocalBrokerSettings()
    {
        var options = new RabbitMqOptions();

        options.Validate();
        options.HostName.ShouldBe("localhost");
        options.Port.ShouldBe(5672);
        options.VirtualHost.ShouldBe("/");
        options.UserName.ShouldBe("guest");
        options.Password.ShouldBe("guest");
        options.ExchangeName.ShouldBe("scorpio.distributed-events");
        options.QueueName.ShouldBe("scorpio.distributed-events");
        options.DeadLetterExchangeName.ShouldBe("scorpio.distributed-events.dead-letter");
        options.DeadLetterQueueName.ShouldBe("scorpio.distributed-events.dead-letter");
        options.PrefetchCount.ShouldBe((ushort)16);
    }

    [Fact]
    public void Validate_AcceptsBoundaryValuesAndCustomTopology()
    {
        var options = new RabbitMqOptions
        {
            HostName = "broker.internal",
            Port = 1,
            VirtualHost = "orders",
            UserName = "publisher",
            Password = "secret",
            ExchangeName = new string('e', 255),
            QueueName = "orders.events",
            DeadLetterExchangeName = "orders.dlx",
            DeadLetterQueueName = "orders.dlq",
            PrefetchCount = 1
        };
        options.Validate();
        options.Port = 65535;
        options.Validate();
    }

    [Theory]
    [InlineData("HostName")]
    [InlineData("VirtualHost")]
    [InlineData("UserName")]
    public void Validate_RejectsMissingConnectionText(string propertyName)
    {
        foreach (var invalid in new[] { "", "  ", null })
        {
            var options = new RabbitMqOptions();
            typeof(RabbitMqOptions).GetProperty(propertyName)!.SetValue(options, invalid);
            Should.Throw<ArgumentException>(() => options.Validate());
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void Validate_RejectsPortOutsideValidRange(int port)
    {
        var options = new RabbitMqOptions { Port = port };
        Should.Throw<ArgumentOutOfRangeException>(() => options.Validate());
    }

    [Theory]
    [InlineData("ExchangeName")]
    [InlineData("QueueName")]
    [InlineData("DeadLetterExchangeName")]
    [InlineData("DeadLetterQueueName")]
    public void Validate_RejectsInvalidBrokerNames(string propertyName)
    {
        var invalidNames = new[] { "", "  ", null, new string('x', 256), "amq.reserved", "AMQ.reserved" };
        foreach (var invalid in invalidNames)
        {
            var options = new RabbitMqOptions();
            typeof(RabbitMqOptions).GetProperty(propertyName)!.SetValue(options, invalid);
            Should.Throw<ArgumentException>(() => options.Validate());
        }
    }

    [Fact]
    public void Validate_RejectsEveryTopologyNameCollision()
    {
        var collisions = new Action<RabbitMqOptions>[]
        {
            o => o.DeadLetterExchangeName = o.ExchangeName,
            o => o.DeadLetterQueueName = o.QueueName,
            o => o.DeadLetterQueueName = o.ExchangeName,
            o => o.DeadLetterExchangeName = o.QueueName
        };

        foreach (var arrange in collisions)
        {
            var options = new RabbitMqOptions();
            arrange(options);
            Should.Throw<ArgumentException>(() => options.Validate());
        }
    }

    [Fact]
    public void Validate_RejectsZeroPrefetch()
    {
        var options = new RabbitMqOptions { PrefetchCount = 0 };
        Should.Throw<ArgumentOutOfRangeException>(() => options.Validate());
    }
}
