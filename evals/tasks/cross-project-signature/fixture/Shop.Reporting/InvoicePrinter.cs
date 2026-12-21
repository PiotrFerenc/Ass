using System.Globalization;
using System.Text;
using Shop.Domain;

namespace Shop.Reporting;

public static class InvoicePrinter
{
    public static string Print(Order order)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Invoice {order.Id} for {order.Customer.Name} ({order.Customer.Country})");
        foreach (var line in order.Lines)
            sb.AppendLine($"  {line.Quantity} x {line.Product.Name,-12} {Money(line.Net),10}");
        sb.AppendLine($"Total: {Money(OrderMath.Total(order))}");
        return sb.ToString();
    }

    private static string Money(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);
}
