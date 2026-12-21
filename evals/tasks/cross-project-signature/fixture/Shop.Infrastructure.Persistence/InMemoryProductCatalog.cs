using Shop.Application;
using Shop.Domain;

namespace Shop.Infrastructure.Persistence;

public sealed class InMemoryProductCatalog(IEnumerable<Product> products) : IProductCatalog
{
    private readonly Dictionary<string, Product> _products = products.ToDictionary(p => p.Sku, StringComparer.OrdinalIgnoreCase);

    public Product Get(string sku) =>
        _products.TryGetValue(sku, out var product) ? product : throw new KeyNotFoundException($"Unknown product '{sku}'.");
}
