namespace Shop.Domain;

public sealed class Order(string id, Customer customer, IReadOnlyList<OrderLine> lines)
{
    public string Id { get; } = id;
    public Customer Customer { get; } = customer;
    public IReadOnlyList<OrderLine> Lines { get; } = lines;
    public OrderStatus Status { get; private set; } = OrderStatus.New;

    public void MarkPaid()
    {
        if (Status != OrderStatus.New) throw new InvalidOperationException($"Order {Id} cannot be paid in status {Status}.");
        Status = OrderStatus.Paid;
    }

    public void Cancel()
    {
        if (Status == OrderStatus.Shipped) throw new InvalidOperationException($"Order {Id} was already shipped.");
        Status = OrderStatus.Cancelled;
    }
}
