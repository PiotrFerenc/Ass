using System.Reflection;
using Shop.Application;
using Shop.Domain;
using Shop.Infrastructure.Notifications;
using Shop.Infrastructure.Persistence;
using Shop.Reporting;

var failures = 0;
void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
    if (!ok) failures++;
}

var catalog = new InMemoryProductCatalog([new Product("DESK", "Desk", 100.00m), new Product("LAMP", "Lamp", 9.99m), new Product("SOFA", "Sofa", 110.00m)]);
var anna = new Customer("C-1", "Anna", "DE");
var piotr = new Customer("C-2", "Piotr", "PL");
var sam = new Customer("C-3", "Sam", "US");

var orders = new InMemoryOrderRepository();
var notifier = new RecordingNotifier();
var checkout = new CheckoutService(orders, catalog, notifier, new LoyaltyService());

var deskForAnna = checkout.Checkout(anna, [("DESK", 1)]);
var deskForPiotr = checkout.Checkout(piotr, [("DESK", 1)]);
var sofaForSam = checkout.Checkout(sam, [("SOFA", 1)]);
var lampForAnna = checkout.Checkout(anna, [("LAMP", 1)]);
var cancelled = checkout.Checkout(piotr, [("SOFA", 2)]);
orders.Find(cancelled.OrderId)!.Cancel();

var totals = typeof(OrderMath).GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.Name == "Total").ToList();
var parameters = totals.Count == 1 ? totals[0].GetParameters() : [];
Check("OrderMath.Total has the single signature (Order, decimal)",
    parameters.Length == 2 && parameters[0].ParameterType == typeof(Order) && parameters[1].ParameterType == typeof(decimal) && !parameters[1].HasDefaultValue);

Check("Receipt total includes German tax", deskForAnna.Total == 119.00m);
Check("Receipt total includes Polish tax", deskForPiotr.Total == 123.00m);
Check("Receipt total of an untaxed country is the net amount", sofaForSam.Total == 110.00m);
Check("Receipt total is rounded to cents", lampForAnna.Total == 11.89m);
Check("Loyalty points are based on the taxed total", deskForAnna.LoyaltyPoints == 11 && sofaForSam.LoyaltyPoints == 11 && deskForPiotr.LoyaltyPoints == 12);

var queries = new OrderQueryService(orders);
Check("Largest order is chosen by taxed total", queries.LargestOrder()?.Id == deskForPiotr.OrderId);
Check("TotalOf returns the taxed total", queries.TotalOf(lampForAnna.OrderId) == 11.89m && queries.TotalOf("missing") is null);

var byCustomer = orders.TotalsByCustomer();
Check("Totals by customer are taxed and skip cancelled orders",
    byCustomer.Count == 3 && byCustomer["C-1"] == 130.89m && byCustomer["C-2"] == 123.00m && byCustomer["C-3"] == 110.00m);

Check("Confirmation message shows the taxed amount", notifier.Messages[0].Contains("Amount due: 119.00.") && notifier.Messages[3].Contains("Amount due: 11.89."));

var report = new SalesReport(orders);
Check("Revenue is the sum of taxed totals", report.Revenue() == 363.89m);
var byCountry = report.RevenueByCountry();
Check("Revenue by country is taxed", byCountry["DE"] == 130.89m && byCountry["PL"] == 123.00m && byCountry["US"] == 110.00m);
Check("Units sold are unchanged", report.UnitsSold() == 4);

Check("Invoice shows the taxed total", InvoicePrinter.Print(orders.Find(deskForPiotr.OrderId)!).Contains("Total: 123.00"));
Check("Top customers are ranked by taxed total", new TopCustomers(orders).Take(2) is [("C-1", 130.89m), ("C-2", 123.00m)]);

return failures == 0 ? 0 : 1;
