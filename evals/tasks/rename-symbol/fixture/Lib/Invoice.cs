namespace Lib;

public sealed class Invoice(OrderCalc calc, IReadOnlyList<decimal> lines)
{
    public decimal Amount => calc.Total(lines);

    public string Describe() => $"Invoice of {lines.Count} lines, total {Amount} (by {nameof(OrderCalc)})";
}
