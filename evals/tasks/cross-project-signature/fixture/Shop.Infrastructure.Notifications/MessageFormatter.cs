using System.Globalization;
using Shop.Domain;

namespace Shop.Infrastructure.Notifications;

public static class MessageFormatter
{
    public static string OrderConfirmation(Order order)
    {
        var total = OrderMath.Total(order).ToString("0.00", CultureInfo.InvariantCulture);
        return $"Dear {order.Customer.Name}, we received your order {order.Id} ({OrderMath.Units(order)} items). Amount due: {total}.";
    }
}
