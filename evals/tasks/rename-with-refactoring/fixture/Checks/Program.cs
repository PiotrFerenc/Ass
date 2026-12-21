using Lib;

var failures = 0;
void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
    if (!ok) failures++;
}

var order = new Order("O-1", "Ada", 120m);
var invoice = new Invoice("I-1", "O-1", 50m, 0.2m);
var cart = CartSummary.Of([10m, 5m]);

Check("Order total", order.Total == 120m);
Check("Invoice total includes tax", invoice.Total == 60m);
Check("Cart total", cart.Total == 15m && cart.Items == 2);
Check("Invoice does not cover the order", !invoice.Covers(order));
Check("Invoice covers a smaller order", invoice.Covers(order with { Total = invoice.Total }));

return failures == 0 ? 0 : 1;
