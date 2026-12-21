using Shop.Domain;

namespace Shop.App;

public static class SampleData
{
    public static readonly IReadOnlyList<Product> Products =
    [
        new("KB-1", "Keyboard", 45.00m),
        new("MS-1", "Mouse", 19.90m),
        new("MN-1", "Monitor", 189.00m),
    ];

    public static readonly Customer Anna = new("C-1", "Anna Schmidt", "DE");
    public static readonly Customer Piotr = new("C-2", "Piotr Nowak", "PL");
    public static readonly Customer Sam = new("C-3", "Sam Miller", "US");
}
