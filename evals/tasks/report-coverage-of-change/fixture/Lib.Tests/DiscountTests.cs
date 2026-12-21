using Lib;
using Xunit;

namespace Lib.Tests;

public class DiscountTests
{
    [Fact]
    public void A_negative_quantity_is_rejected() => Assert.Throws<ArgumentOutOfRangeException>(() => Discount.RateFor(-1));

    [Theory]
    [InlineData(0, 0)]
    [InlineData(9, 0)]
    [InlineData(10, 0.10)]
    [InlineData(50, 0.10)]
    public void Ten_items_or_more_get_ten_percent(int quantity, double expected) => Assert.Equal((decimal)expected, Discount.RateFor(quantity));

    [Fact]
    public void Apply_takes_the_discount_off_the_amount() => Assert.Equal(180m, Discount.Apply(200m, 10));
}
