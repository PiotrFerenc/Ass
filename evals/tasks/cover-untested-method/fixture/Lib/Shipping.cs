namespace Lib;

/// <summary>Shipping fees.</summary>
public static class Shipping
{
    /// <summary>Orders of 50 or more ship for free.</summary>
    public static bool IsFree(decimal subtotal)
    {
        return subtotal >= 50m;
    }

    /// <summary>
    /// The fee for a parcel: the base fee of 5 covers the first two kilograms, every further kilogram costs 1.5,
    /// and express delivery doubles the total.
    /// </summary>
    public static decimal Cost(decimal weightKg, bool express)
    {
        if (weightKg <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(weightKg), "Weight must be positive.");
        }

        var cost = 5m;
        if (weightKg > 2m)
        {
            cost += (weightKg - 2m) * 1.5m;
        }

        if (express)
        {
            cost *= 2m;
        }

        return cost;
    }
}
