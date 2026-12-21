using Lib.Catalog;

namespace Lib.Sales;

public sealed class PriceList(Discount discount)
{
    public IReadOnlyList<(string Sku, decimal Price)> For(IEnumerable<Product> products) =>
        products.Select(p => (p.Sku, discount.Apply(p))).ToList();
}
