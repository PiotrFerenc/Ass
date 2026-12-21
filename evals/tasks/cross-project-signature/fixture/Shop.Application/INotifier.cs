using Shop.Domain;

namespace Shop.Application;

public interface INotifier
{
    void OrderPlaced(Order order);
}
