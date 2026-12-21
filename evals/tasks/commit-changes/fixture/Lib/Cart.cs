namespace Lib;

public sealed class Cart
{
    private readonly List<(string Name, decimal UnitPrice, int Quantity)> _items = [];

    public void Add(string name, decimal unitPrice, int quantity = 1)
    {
        if (quantity <= 0) throw new ArgumentOutOfRangeException(nameof(quantity));
        _items.Add((name, unitPrice, quantity));
    }

    public int ItemCount => _items.Sum(i => i.Quantity);

    public decimal Total => _items.Sum(i => i.UnitPrice);
}
