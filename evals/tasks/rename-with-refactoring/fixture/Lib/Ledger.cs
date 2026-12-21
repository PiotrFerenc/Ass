namespace Lib;

public sealed class Ledger(IReadOnlyList<Order> orders, IReadOnlyList<Invoice> invoices)
{
    public decimal Ordered => orders.Sum(o => o.Total);

    public decimal Invoiced => invoices.Sum(i => i.Total);

    /// <summary>Amount of every order that is not covered by its invoices yet.</summary>
    public IReadOnlyDictionary<string, decimal> Outstanding() =>
        orders
            .Select(o => (o.Id, Open: o.Total - invoices.Where(i => i.OrderId == o.Id).Sum(i => i.Total)))
            .Where(x => x.Open > 0)
            .ToDictionary(x => x.Id, x => x.Open);

    public Invoice? Largest() => invoices.MaxBy(i => i.Total);

    public string Describe() =>
        $"{orders.Count} orders by {nameof(Order)}.{nameof(Order.Total)}, {invoices.Count} invoices by {nameof(Invoice)}.{nameof(Invoice.Total)}";
}
