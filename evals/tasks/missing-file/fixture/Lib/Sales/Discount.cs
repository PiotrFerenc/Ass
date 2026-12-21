using Lib.Catalog;

namespace Lib.Sales;

/// <summary>A percentage discount on a product price.</summary>
public sealed class Discount(decimal percent)
{
    public decimal Percent { get; } = percent < 0 ? 0 : percent;

    public decimal Apply(Product product) => Math.Round(product.Price * (1 - Percent / 100m), 2);
}
