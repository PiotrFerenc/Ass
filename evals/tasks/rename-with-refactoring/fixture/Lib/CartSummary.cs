namespace Lib;

public sealed record CartSummary(int Items, decimal Total)
{
    public static CartSummary Of(IEnumerable<decimal> prices)
    {
        var list = prices.ToList();
        return new CartSummary(list.Count, list.Sum());
    }
}
