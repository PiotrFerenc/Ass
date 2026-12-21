namespace Lib;

/// <summary>Amounts of one order line.</summary>
public static class Cart
{
    public static decimal Subtotal(decimal unitPrice, int quantity)
    {
        if (quantity < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(quantity), "Quantity must not be negative.");
        }

        return unitPrice * quantity;
    }

    /// <summary>Ten items or more get ten percent off.</summary>
    public static decimal DiscountRate(int quantity)
    {
        if (quantity >= 10)
        {
            return 0.10m;
        }

        return 0m;
    }
}
