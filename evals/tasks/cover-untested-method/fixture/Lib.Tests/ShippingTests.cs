using Lib;
using Xunit;

namespace Lib.Tests;

public class ShippingTests
{
    [Fact]
    public void Orders_below_the_limit_pay_for_shipping() => Assert.False(Shipping.IsFree(49.99m));

    [Fact]
    public void Orders_from_the_limit_ship_for_free() => Assert.True(Shipping.IsFree(50m));
}
