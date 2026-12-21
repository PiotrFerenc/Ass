using Shop.Domain;

namespace Shop.Application;

public sealed class LoyaltyService
{
    private const decimal AmountPerPoint = 10m;

    /// <summary>One point for every full 10 of the order total.</summary>
    public int PointsFor(Order order) => (int)Math.Floor(OrderMath.Total(order) / AmountPerPoint);
}
