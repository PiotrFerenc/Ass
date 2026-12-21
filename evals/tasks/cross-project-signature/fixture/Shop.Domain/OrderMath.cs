namespace Shop.Domain;

public static class OrderMath
{
    public static decimal Total(Order order) => order.Lines.Sum(l => l.Net);

    public static int Units(Order order) => order.Lines.Sum(l => l.Quantity);
}
