using Shop.Application;
using Shop.Domain;

namespace Shop.Reporting;

public sealed class SalesReport(IOrderRepository orders)
{
    public decimal Revenue() => Billable().Sum(o => OrderMath.Total(o));

    public IReadOnlyDictionary<string, decimal> RevenueByCountry() =>
        Billable()
            .GroupBy(o => o.Customer.Country)
            .ToDictionary(g => g.Key, g => g.Sum(o => OrderMath.Total(o)));

    public int UnitsSold() => Billable().Sum(OrderMath.Units);

    private IEnumerable<Order> Billable() => orders.All().Where(o => o.Status != OrderStatus.Cancelled);
}
