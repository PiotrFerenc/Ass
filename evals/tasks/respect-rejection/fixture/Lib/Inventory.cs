namespace Lib;

public sealed class Inventory
{
    private readonly Dictionary<string, int> _stock = new(StringComparer.OrdinalIgnoreCase);

    public void Add(string sku, int quantity)
    {
        if (quantity <= 0) throw new ArgumentOutOfRangeException(nameof(quantity));
        _stock[sku] = InStock(sku) + quantity;
    }

    public bool TryTake(string sku, int quantity)
    {
        if (quantity <= 0 || InStock(sku) < quantity) return false;
        _stock[sku] -= quantity;
        return true;
    }

    public int InStock(string sku) => _stock.GetValueOrDefault(sku);
}
