using System.Reflection;
using System.Runtime.InteropServices;

namespace Ass.Agent.Prompt;

internal static class SystemPromptBuilder
{
    /// <summary>Bump when the prompt changes materially; it is part of the session config hash.</summary>
    public const string Version = "1";

    private static readonly Lazy<string> Template = new(() =>
    {
        using var s = typeof(SystemPromptBuilder).Assembly.GetManifestResourceStream("Ass.Agent.Prompt.SystemPrompt.md")
            ?? throw new InvalidOperationException("System prompt resource missing.");
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    });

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
