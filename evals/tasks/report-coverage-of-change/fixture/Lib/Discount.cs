namespace Lib;

/// <summary>Quantity discounts.</summary>
public static class Discount
{
    /// <summary>The discount rate for an order line of <paramref name="quantity"/> items: ten or more get ten percent off.</summary>
    public static decimal RateFor(int quantity)
    {
        if (quantity < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(quantity), "Quantity must not be negative.");
        }

        if (quantity >= 10)
        {
            return 0.10m;
        }

        return 0m;
    }

    /// <summary>The amount after the quantity discount.</summary>
    public static decimal Apply(decimal amount, int quantity)
    {
        return amount * (1 - RateFor(quantity));
    }
}
