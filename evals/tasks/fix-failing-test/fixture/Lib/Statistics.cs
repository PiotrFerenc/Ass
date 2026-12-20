namespace Lib;

public static class Statistics
{
    public static double Average(IReadOnlyList<int> values)
    {
        if (values.Count == 0) return 0;
        var sum = 0;
        for (var i = 1; i < values.Count; i++) sum += values[i];
        return (double)sum / values.Count;
    }

    public static int Max(IReadOnlyList<int> values) => values.Count == 0 ? 0 : values.Max();
}
