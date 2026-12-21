using System.Globalization;
using Shop.App;
using Shop.Application;
using Shop.Domain;
using Shop.Infrastructure.Notifications;
using Shop.Infrastructure.Persistence;
using Shop.Reporting;

var orders = new InMemoryOrderRepository();
var checkout = new CheckoutService(orders, new InMemoryProductCatalog(SampleData.Products), new ConsoleNotifier(Console.Out), new LoyaltyService());

checkout.Checkout(SampleData.Anna, [("KB-1", 1), ("MS-1", 2)]);
checkout.Checkout(SampleData.Piotr, [("MN-1", 1)]);
checkout.Checkout(SampleData.Sam, [("MS-1", 3)]);

Console.WriteLine();
foreach (var order in orders.All())
{
    var total = OrderMath.Total(order).ToString("0.00", CultureInfo.InvariantCulture);
    Console.WriteLine($"{order.Id}  {order.Customer.Name,-14} {order.Status,-8} {total,10}");
}

Console.WriteLine();
Console.Write(InvoicePrinter.Print(orders.All()[0]));
Console.WriteLine();
Console.WriteLine($"Revenue: {new SalesReport(orders).Revenue().ToString("0.00", CultureInfo.InvariantCulture)}");
