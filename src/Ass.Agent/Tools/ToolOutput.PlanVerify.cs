using Ass.Application.Models;

namespace Ass.Agent.Tools;

internal static partial class ToolOutput
{
    public static string PlanVerification(PlanVerification v)
    {
        var lines = v.Items.Select(i =>
        {
            var label = i.Status switch { PlanRefStatus.Ok => "OK", PlanRefStatus.Missing => "MISSING", _ => "REJECTED" };
            var text = $"{label} {i.Kind}: {i.Reference}";
            if (!string.IsNullOrEmpty(i.Note)) text += $" ({i.Note})";
            if (!string.IsNullOrEmpty(i.Suggestion)) text += $" -> did you mean: {i.Suggestion}";
            return text;
        }).ToList();
        lines.Add($"Verified: {v.OkCount}/{v.Items.Count} references");
        return Bound(string.Join('\n', lines));
    }
}
