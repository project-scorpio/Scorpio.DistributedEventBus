using System.Text;

using Shouldly;

using Xunit;

namespace Scorpio.DistributedEventBus.Tests;

public sealed class DistributedEventNamesTests
{
    [Fact]
    public void GetEventName_UsesCustomName()
    {
        DistributedEventNames.GetEventName<TestOrderShipped>().ShouldBe("tests.order-shipped");
        DistributedEventNames.GetEventName(typeof(TestOrderShipped)).ShouldBe("tests.order-shipped");
    }

    [Fact]
    public void GetEventName_FallsBackToFullName()
    {
        DistributedEventNames.GetEventName<TestOrderCreated>().ShouldBe(typeof(TestOrderCreated).FullName);
        DistributedEventNames.GetEventName(typeof(ITestEventContract)).ShouldBe(typeof(ITestEventContract).FullName);
        DistributedEventNames.GetEventName(typeof(TestPointEvent)).ShouldBe(typeof(TestPointEvent).FullName);
        DistributedEventNames.GetEventName(typeof(TestColorEvent)).ShouldBe(typeof(TestColorEvent).FullName);
    }

    [Fact]
    public void GetEventName_RejectsNullType()
    {
        Should.Throw<ArgumentNullException>(() => DistributedEventNames.GetEventName(null!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Attribute_RejectsEmptyName(string name)
    {
        Should.Throw<ArgumentException>(() => new DistributedEventNameAttribute(name));
    }

    [Fact]
    public void Attribute_RejectsNullName()
    {
        Should.Throw<ArgumentException>(() => new DistributedEventNameAttribute(null!));
    }

    [Fact]
    public void Attribute_UsesUtf8ByteLimitIncludingMultibyteCharacters()
    {
        var exactly255Ascii = new string('a', 255);
        new DistributedEventNameAttribute(exactly255Ascii).Name.Length.ShouldBe(255);
        Should.Throw<ArgumentException>(() => new DistributedEventNameAttribute(new string('a', 256)));
        Should.Throw<ArgumentException>(() => new DistributedEventNameAttribute(new string('中', 85) + "aa"));

        // 85 characters occupy exactly 255 UTF-8 bytes.
        var exactly255Multibyte = new string('中', 85);
        Encoding.UTF8.GetByteCount(exactly255Multibyte).ShouldBe(255);
        new DistributedEventNameAttribute(exactly255Multibyte).Name.ShouldBe(exactly255Multibyte);
    }
}
