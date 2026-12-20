using Lib;

var failures = 0;
void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
    if (!ok) failures++;
}

var calc = new OrderCalc(0.1m);
Check("Total with 10% tax", calc.Total([10m, 20m]) == 33m);
Check("Invoice amount", new Invoice(calc, [100m]).Amount == 110m);
Check("Revenue", Reports.Revenue([new Invoice(OrderCalc.Default(), [50m])]) == 60m);
Check("QuickTotal", Reports.QuickTotal(10m) == 12m);

return failures == 0 ? 0 : 1;
