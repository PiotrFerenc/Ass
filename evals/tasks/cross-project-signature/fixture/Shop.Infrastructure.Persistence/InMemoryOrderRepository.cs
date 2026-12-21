using Shop.Application;
using Shop.Domain;

namespace Shop.Infrastructure.Persistence;

public sealed class InMemoryOrderRepository : IOrderRepository
{
    private readonly Dictionary<string, Order> _orders = new(StringComparer.Ordinal);

    public void Save(Order order) => _orders[order.Id] = order;

    public Order? Find(string id) => _orders.GetValueOrDefault(id);

    public IReadOnlyList<Order> All() => _orders.Values.OrderBy(o => o.Id, StringComparer.Ordinal).ToList();

    public IReadOnlyDictionary<string, decimal> TotalsByCustomer() =>
        _orders.Values
            .Where(o => o.Status != OrderStatus.Cancelled)
            .GroupBy(o => o.Customer.Id)
            .ToDictionary(g => g.Key, g => g.Select(OrderMath.Total).Sum());
}
