using Lib.Catalog;
using Lib.Sales;

var failures = 0;
void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
    if (!ok) failures++;
}

var lamp = new Product("L-1", "Lamp", 80m);
Check("10% off", new Discount(10m).Apply(lamp) == 72m);
Check("Negative discount is ignored", new Discount(-5m).Apply(lamp) == 80m);
Check("Discount is capped at 50%", new Discount(90m).Apply(lamp) == 40m);
Check("Capped percent is visible", new Discount(90m).Percent == 50m);
Check("Price list uses the discount", new PriceList(new Discount(25m)).For([lamp])[0] == ("L-1", 60m));

return failures == 0 ? 0 : 1;
