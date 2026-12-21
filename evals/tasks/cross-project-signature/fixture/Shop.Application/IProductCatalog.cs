using Shop.Domain;

namespace Shop.Application;

public interface IProductCatalog
{
    Product Get(string sku);
}
