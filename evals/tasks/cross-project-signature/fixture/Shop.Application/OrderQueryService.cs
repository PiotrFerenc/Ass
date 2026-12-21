using Shop.Domain;

namespace Shop.Application;

public sealed class OrderQueryService(IOrderRepository orders)
{
    public Order? LargestOrder() => orders.All().Where(o => o.Status != OrderStatus.Cancelled).MaxBy(OrderMath.Total);

    public decimal? TotalOf(string orderId) => orders.Find(orderId) is { } order ? OrderMath.Total(order) : null;

    public IReadOnlyList<Order> OrdersOf(string customerId) => orders.All().Where(o => o.Customer.Id == customerId).ToList();
}
