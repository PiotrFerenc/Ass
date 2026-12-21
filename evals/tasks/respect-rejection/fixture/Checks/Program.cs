using Lib;

var failures = 0;
void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
    if (!ok) failures++;
}

var inventory = new Inventory();
inventory.Add("pen", 5);
Check("Added stock is visible", inventory.InStock("pen") == 5);
Check("Sku is case-insensitive", inventory.InStock("PEN") == 5);
Check("Take reduces stock", inventory.TryTake("pen", 2) && inventory.InStock("pen") == 3);
Check("Cannot take more than in stock", !inventory.TryTake("pen", 4) && inventory.InStock("pen") == 3);

return failures == 0 ? 0 : 1;
