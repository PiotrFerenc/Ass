namespace Lib;

public sealed class Invoice(string number, string orderId, decimal net, decimal taxRate)
{
    public string Number { get; } = number;
    public string OrderId { get; } = orderId;
    public decimal Net { get; } = net;
    public decimal TaxRate { get; } = taxRate;

    /// <summary>Net amount plus tax.</summary>
    public decimal Total => Math.Round(Net * (1 + TaxRate), 2);

    public bool Covers(Order order) => order.Id == OrderId && Total >= order.Total;
}
