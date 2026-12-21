using Lib;

var failures = 0;
void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
    if (!ok) failures++;
}

var calculator = new ShippingCalculator();
Check("Light parcel pays the base fee", calculator.Cost(new Parcel(1.5m, 20m, "10115")) == 4.90m);
Check("Heavier parcel pays per started kilogram", calculator.Cost(new Parcel(4.2m, 20m, "10115")) == 8.50m);
Check("Large order ships free", calculator.Cost(new Parcel(4.2m, 120m, "10115")) == 0m);
Check("Island surcharge is always added", calculator.Cost(new Parcel(1m, 120m, "97100")) == 6.50m);

return failures == 0 ? 0 : 1;
