using Lib;
using Xunit;

namespace Lib.Tests;

public class CartTests
{
    [Fact]
    public void Subtotal_multiplies_price_and_quantity() => Assert.Equal(7.5m, Cart.Subtotal(2.5m, 3));

    [Fact]
    public void Subtotal_rejects_a_negative_quantity() => Assert.Throws<ArgumentOutOfRangeException>(() => Cart.Subtotal(1m, -1));

    [Theory]
    [InlineData(9, 0)]
    [InlineData(10, 0.10)]
    [InlineData(25, 0.10)]
    public void DiscountRate_starts_at_ten_items(int quantity, double expected) => Assert.Equal((decimal)expected, Cart.DiscountRate(quantity));
}
