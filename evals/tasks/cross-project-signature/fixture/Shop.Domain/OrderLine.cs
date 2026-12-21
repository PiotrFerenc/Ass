namespace Shop.Domain;

public sealed record OrderLine(Product Product, int Quantity)
{
    public decimal Net => Product.UnitPrice * Quantity;
}
