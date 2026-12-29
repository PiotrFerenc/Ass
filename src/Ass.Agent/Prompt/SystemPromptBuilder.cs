using System.Reflection;
using System.Runtime.InteropServices;
using Ass.Agent.Tools;

namespace Ass.Agent.Prompt;

internal static partial class SystemPromptBuilder
{
    private static readonly Lazy<string> Template = new(() => Load("SystemPrompt.md"));
    private static readonly Lazy<string> Plan = new(() => Load("PlanMode.md"));
    private static readonly Lazy<string> Execute = new(() => Load("ExecuteMode.md"));

    /// <summary>Instructions of the PLAN mode, delivered by the mode provider (not part of the system prompt, which stays stable for prompt caching).</summary>
    public static string PlanMode => PlanModeFor(ToolFeatures.All);

    public static string PlanModeFor(ToolFeatures features) => ApplyFeatures(Plan.Value, features);

    private static readonly Lazy<string> Research = new(() => Load("ResearchAgent.md"));
    private static readonly Lazy<string> Review = new(() => Load("ReviewAgent.md"));

    /// <summary>Instructions of the read-only sub-agents behind <c>delegate</c>, one per profile.</summary>
    public static string ResearchAgent => Research.Value;
    public static string ReviewAgent => Review.Value;

    private static readonly Lazy<string> Custom = new(() => Load("CustomAgent.md"));

    /// <summary>Instructions of a sub-agent whose role the main agent wrote: the fixed rules come first and hold whatever the role says.</summary>
    public static string CustomAgent(string role, int maxAnswerChars) => Custom.Value
        .Replace("{{MAX_ANSWER}}", maxAnswerChars.ToString(System.Globalization.CultureInfo.InvariantCulture))
        .Replace("{{ROLE}}", role.Trim());   // last: the role is not a template

    private static readonly Lazy<string> Edit = new(() => Load("EditAgent.md"));

    /// <summary>Instructions of a sub-agent that edits in its own worktree. The conventions of the repository come with it, because it writes code.</summary>
    public static string EditAgent(string role, string? projectMemory, int maxAnswerChars)
    {
        // Split first: neither the role nor the memory is a template.
        var parts = Edit.Value.Replace("{{MAX_ANSWER}}", maxAnswerChars.ToString(System.Globalization.CultureInfo.InvariantCulture)).Split("{{ROLE}}");
        return parts[0] + role.Trim() + parts[1].Replace("{{PROJECT_MEMORY}}",
            string.IsNullOrWhiteSpace(projectMemory) ? "" : $"\n# Project memory (conventions of this repository)\n{projectMemory.Trim()}\n");
    }

    /// <summary>Instructions of the EXECUTE mode, see <see cref="PlanMode"/>.</summary>
    public static string ExecuteMode => ExecuteModeFor(ToolFeatures.All);

    public static string ExecuteModeFor(ToolFeatures features) => ApplyFeatures(Execute.Value, features);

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

    /// <summary>
    /// Keeps or drops the feature blocks of a prompt. A block is written on its own lines as
    /// <c>&lt;!-- if:NAME --&gt;</c> ... <c>&lt;!-- end:NAME --&gt;</c> (kept when the feature is on) or
    /// <c>&lt;!-- ifnot:NAME --&gt;</c> ... <c>&lt;!-- end:NAME --&gt;</c> (kept when it is off). Names: KNOWLEDGE, OPENSPEC.
    /// </summary>
    internal static string ApplyFeatures(string template, ToolFeatures features) =>
        FeatureBlock().Replace(template.ReplaceLineEndings("\n"), m =>
        {
            var on = m.Groups["name"].Value switch
            {
                "KNOWLEDGE" => features.KnowledgeBase,
                "OPENSPEC" => features.OpenSpec,
                var other => throw new InvalidOperationException($"Unknown prompt feature '{other}'."),
            };
            return on == (m.Groups["kind"].Value == "if") ? m.Groups["body"].Value : "";
        });

    [System.Text.RegularExpressions.GeneratedRegex(@"^<!-- (?<kind>if|ifnot):(?<name>[A-Z]+) -->\n(?<body>.*?)^<!-- end:\k<name> -->\n?", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Singleline)]
    private static partial System.Text.RegularExpressions.Regex FeatureBlock();

    public static string Build(string workspaceRoot, string? projectMemory, string? os = null, ToolFeatures? features = null)
    {
        var memory = string.IsNullOrWhiteSpace(projectMemory)
            ? ""
            : $"\n# Project memory (conventions of this repository)\n{projectMemory.Trim()}\n";
        return ApplyFeatures(Template.Value, features ?? ToolFeatures.All)
            .Replace("{{WORKSPACE_ROOT}}", workspaceRoot)
            .Replace("{{OS}}", os ?? RuntimeInformation.OSDescription)
            .Replace("{{PROJECT_MEMORY}}", memory);
    }
}
