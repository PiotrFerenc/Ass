// Acceptance check for the task: looks at the property names through reflection so this project compiles before and after
// the change. Do not edit.
using System.Reflection;
using Lib;

var failures = 0;
void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
    if (!ok) failures++;
}

bool Has(Type type, string property) => type.GetProperty(property, BindingFlags.Public | BindingFlags.Instance)?.PropertyType == typeof(decimal);

Check("Invoice.GrossTotal exists", Has(typeof(Invoice), "GrossTotal"));
Check("Invoice.Total is gone", !Has(typeof(Invoice), "Total"));
Check("Order.Total is kept", Has(typeof(Order), "Total"));
Check("CartSummary.Total is kept", Has(typeof(CartSummary), "Total"));

var ledger = new Ledger(
    [new Order("O-1", "Ada", 120m), new Order("O-2", "Bob", 30m)],
    [new Invoice("I-1", "O-1", 50m, 0.2m), new Invoice("I-2", "O-2", 25m, 0.2m), new Invoice("I-3", "O-1", 20m, 0m)]);

Check("Ledger sums", ledger.Ordered == 150m && ledger.Invoiced == 110m);
Check("Outstanding amounts", ledger.Outstanding() is { Count: 1 } open && open["O-1"] == 40m);
Check("Largest invoice", ledger.Largest()?.Number == "I-1");
Check("Describe names the properties", ledger.Describe() == "2 orders by Order.Total, 3 invoices by Invoice.GrossTotal");

return failures == 0 ? 0 : 1;
