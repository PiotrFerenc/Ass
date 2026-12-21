using Shop.Application;

namespace Shop.Reporting;

public sealed class TopCustomers(IOrderRepository orders)
{
    public IReadOnlyList<(string CustomerId, decimal Total)> Take(int count) =>
        orders.TotalsByCustomer()
            .OrderByDescending(p => p.Value)
            .ThenBy(p => p.Key, StringComparer.Ordinal)
            .Take(count)
            .Select(p => (p.Key, p.Value))
            .ToList();
}
