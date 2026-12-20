namespace Lib;

public static class Reports
{
    public static decimal Revenue(IEnumerable<Invoice> invoices) => invoices.Sum(i => i.Amount);

    public static decimal QuickTotal(params decimal[] prices) => OrderCalc.Default().Total(prices);
}
