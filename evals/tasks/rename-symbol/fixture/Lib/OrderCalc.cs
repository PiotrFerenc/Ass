namespace Lib;

/// <summary>Computes order totals.</summary>
public sealed class OrderCalc
{
    private readonly decimal _taxRate;

    public OrderCalc(decimal taxRate) => _taxRate = taxRate;

    public decimal Total(IEnumerable<decimal> prices) => Math.Round(prices.Sum() * (1 + _taxRate), 2);

    public static OrderCalc Default() => new(0.2m);
}
