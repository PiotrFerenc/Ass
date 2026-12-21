namespace Lib;

public sealed class ShippingCalculator
{
    private const decimal FreeShippingFrom = 75m;
    private const decimal BaseFee = 4.90m;
    private const decimal FeePerExtraKg = 1.20m;
    private const decimal IncludedKg = 2m;
    private const decimal MaxWeightKg = 30m;
    private const decimal IslandSurcharge = 6.50m;

    public decimal Cost(Parcel parcel)
    {
        if (parcel.WeightKg <= 0) throw new ArgumentOutOfRangeException(nameof(parcel), "Weight must be positive.");
        if (parcel.WeightKg > MaxWeightKg) throw new InvalidOperationException("Parcel is too heavy for standard shipping.");

        var surcharge = IsIsland(parcel.PostalCode) ? IslandSurcharge : 0m;
        if (parcel.OrderValue >= FreeShippingFrom) return surcharge;

        var extraKg = Math.Max(0m, Math.Ceiling(parcel.WeightKg - IncludedKg));
        return BaseFee + extraKg * FeePerExtraKg + surcharge;
    }

    private static bool IsIsland(string postalCode) => postalCode.StartsWith("97", StringComparison.Ordinal);
}
