using System.Reflection;
using System.Runtime.InteropServices;

namespace Ass.Agent.Prompt;

internal static class SystemPromptBuilder
{
    private static readonly Lazy<string> Template = new(() => Load("SystemPrompt.md"));
    private static readonly Lazy<string> Plan = new(() => Load("PlanMode.md"));
    private static readonly Lazy<string> Execute = new(() => Load("ExecuteMode.md"));

    /// <summary>Instructions of the PLAN mode, delivered by the mode provider (not part of the system prompt, which stays stable for prompt caching).</summary>
    public static string PlanMode => Plan.Value;

    private static readonly Lazy<string> Explore = new(() => Load("ExploreMode.md"));

    /// <summary>Instructions of the read-only explore sub-agent.</summary>
    public static string ExploreMode => Explore.Value;

    /// <summary>Instructions of the EXECUTE mode, see <see cref="PlanMode"/>.</summary>
    public static string ExecuteMode => Execute.Value;

    /// <summary>Fingerprint of the prompt contents (system template + both mode prompts); part of the session config hash.</summary>
    internal static string ContentFingerprint => Fingerprint(Template.Value, Plan.Value, Execute.Value);

    internal static string Fingerprint(string template, string plan, string execute)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var part in new[] { template, plan, execute })
            sb.Append(part.Length).Append(':').Append(part).Append('\n');
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static string Load(string file)
    {
        using var s = typeof(SystemPromptBuilder).Assembly.GetManifestResourceStream("Ass.Agent.Prompt." + file)
            ?? throw new InvalidOperationException($"Prompt resource '{file}' missing.");
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    public static string Build(string workspaceRoot, string? projectMemory, string? os = null)
    {
        var memory = string.IsNullOrWhiteSpace(projectMemory)
            ? ""
            : $"\n# Project memory (conventions of this repository)\n{projectMemory.Trim()}\n";
        return Template.Value
            .Replace("{{WORKSPACE_ROOT}}", workspaceRoot)
            .Replace("{{OS}}", os ?? RuntimeInformation.OSDescription)
            .Replace("{{PROJECT_MEMORY}}", memory);
    }
}
