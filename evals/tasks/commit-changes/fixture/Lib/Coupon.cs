namespace Lib;

public sealed record Coupon(string Code, decimal Amount)
{
    public decimal ApplyTo(Cart cart) => Math.Max(0m, cart.Total - Amount);
}
