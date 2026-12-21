namespace Shop.Domain;

/// <summary>Sales tax rates by country code.</summary>
public static class TaxTable
{
    private static readonly Dictionary<string, decimal> Rates = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DE"] = 0.19m,
        ["FR"] = 0.20m,
        ["PL"] = 0.23m,
    };

    /// <summary>Rate as a fraction (0.19 = 19%); countries without an entry are not taxed.</summary>
    public static decimal RateFor(string country) => Rates.GetValueOrDefault(country, 0m);
}
