using Shop.Domain;

namespace Shop.Application;

public sealed class CheckoutService(IOrderRepository orders, IProductCatalog catalog, INotifier notifier, LoyaltyService loyalty)
{
    private int _nextNumber = 1;

    public Receipt Checkout(Customer customer, IEnumerable<(string Sku, int Quantity)> items)
    {
        var lines = items.Select(i => new OrderLine(catalog.Get(i.Sku), i.Quantity)).ToList();
        if (lines.Count == 0) throw new InvalidOperationException("An order needs at least one line.");

        var order = new Order($"O-{_nextNumber++:000}", customer, lines);
        var total = OrderMath.Total(order);
        order.MarkPaid();
        orders.Save(order);
        notifier.OrderPlaced(order);
        return new Receipt(order.Id, total, loyalty.PointsFor(order));
    }
}
