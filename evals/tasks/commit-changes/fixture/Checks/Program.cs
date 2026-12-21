using Lib;

var failures = 0;
void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
    if (!ok) failures++;
}

var cart = new Cart();
cart.Add("notebook", 3.50m, 2);
cart.Add("pen", 1.20m);
Check("Item count sums quantities", cart.ItemCount == 3);
Check("Total multiplies by quantity", cart.Total == 8.20m);
Check("Coupon is subtracted from the total", new Coupon("WELCOME", 2m).ApplyTo(cart) == 6.20m);
Check("Coupon never makes the total negative", new Coupon("BIG", 50m).ApplyTo(cart) == 0m);

return failures == 0 ? 0 : 1;
