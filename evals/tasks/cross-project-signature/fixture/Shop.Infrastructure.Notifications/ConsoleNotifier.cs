using Shop.Application;
using Shop.Domain;

namespace Shop.Infrastructure.Notifications;

public sealed class ConsoleNotifier(TextWriter output) : INotifier
{
    public void OrderPlaced(Order order) => output.WriteLine("[mail] " + MessageFormatter.OrderConfirmation(order));
}
