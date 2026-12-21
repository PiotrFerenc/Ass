using Shop.Domain;

namespace Shop.Application;

public interface IOrderRepository
{
    void Save(Order order);
    Order? Find(string id);
    IReadOnlyList<Order> All();
    IReadOnlyDictionary<string, decimal> TotalsByCustomer();
}
