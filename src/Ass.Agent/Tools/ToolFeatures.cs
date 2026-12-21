using Ass.Application.Abstractions;
using Ass.Application.Models;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

/// <summary>
/// Optional tool groups. A group that cannot work in the workspace is left out of the agent, because every tool definition is sent with
/// every model request. The matching prompt sections follow the same switches.
/// </summary>
public sealed record ToolFeatures(bool EntityFramework, bool KnowledgeBase, bool OpenSpec, bool Coverage = false)
{
    public static ToolFeatures All { get; } = new(true, true, true, true);

    /// <summary>The features implied by a tool list (a feature is on when at least one of its tools is present).</summary>
    public static ToolFeatures FromTools(IEnumerable<AITool> tools)
    {
        var names = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        return new ToolFeatures(ToolNames.EfAll.Any(names.Contains), ToolNames.KnowledgeAll.Any(names.Contains), ToolNames.OpenSpecAll.Any(names.Contains),
            ToolNames.CoverageAll.Any(names.Contains));
    }

    /// <summary>True when the tool belongs to a group that is switched off.</summary>
    public bool Excludes(string toolName) =>
        (!EntityFramework && ToolNames.EfAll.Contains(toolName)) ||
        (!KnowledgeBase && ToolNames.KnowledgeAll.Contains(toolName)) ||
        (!OpenSpec && ToolNames.OpenSpecAll.Contains(toolName)) ||
        (!Coverage && ToolNames.CoverageAll.Contains(toolName));

    /// <summary>The tools without the groups that are switched off; order is preserved.</summary>
    public IReadOnlyList<AITool> Select(IEnumerable<AITool> tools) => tools.Where(t => !Excludes(t.Name)).ToList();
}

/// <summary>Decides which optional tool groups the agent gets for the current workspace and settings.</summary>
public interface IToolFeatureDetector
{
    ToolFeatures Detect(AssSettings settings);
}

/// <summary>
/// Looks only at facts of the workspace and the settings, so the answer is the same on every start of the same workspace (the tool
/// names are part of the session config hash: a changing tool set would make saved sessions impossible to resume):
/// EF tools when a project or props file references an EntityFrameworkCore package (or the repo pins the dotnet-ef tool),
/// knowledge-base tools when Ass:KnowledgeBasePath is set, OpenSpec tools when the openspec/ directory exists, coverage tools when a
/// project or props file names a coverage collector (coverlet.collector, Microsoft.CodeCoverage, Microsoft.Testing.Extensions.CodeCoverage).
/// The decision is made when the agent is built; adding EF, a collector or openspec/ later takes effect in the next session.
/// </summary>
internal sealed class WorkspaceToolFeatureDetector(IWorkspaceRoot workspace) : IToolFeatureDetector
{
    internal const int MaxDepth = 8, MaxDirectories = 4_000, MaxFileBytes = 1_000_000;
    private static readonly string[] SkippedDirectories = ["bin", "obj", "node_modules", "packages", "TestResults"];

    public ToolFeatures Detect(AssSettings settings) => Detect(workspace.RootPath, settings);

    internal static ToolFeatures Detect(string root, AssSettings settings) => new(
        EntityFramework: ReferencesEntityFramework(root),
        KnowledgeBase: !string.IsNullOrWhiteSpace(settings.KnowledgeBasePath),
        OpenSpec: Directory.Exists(Path.Combine(root, "openspec")),
        Coverage: ReferencesCoverageCollector(root));

    internal static bool ReferencesEntityFramework(string root) =>
        AnyProjectFileContains(root, ["EntityFrameworkCore"], Path.Combine(root, ".config", "dotnet-tools.json"), "dotnet-ef");

    /// <summary>True when a project, props or targets file names one of the collector packages the coverage tools know.</summary>
    internal static bool ReferencesCoverageCollector(string root) =>
        AnyProjectFileContains(root, Ass.Application.Features.Coverage.CoverageCollectors.Markers, null, null);

    private static bool AnyProjectFileContains(string root, IReadOnlyList<string> texts, string? extraFile, string? extraText)
    {
        try
        {
            if (extraFile is not null && Contains(extraFile, [extraText!])) return true;
            // Breadth-first in ordinal order: with the directory cap the same directories are visited on every run.
            var queue = new Queue<(string Dir, int Depth)>();
            queue.Enqueue((root, 0));
            var visited = 0;
            while (queue.Count > 0 && visited++ < MaxDirectories)
            {
                var (dir, depth) = queue.Dequeue();
                foreach (var file in Safe(() => Directory.EnumerateFiles(dir)).Order(StringComparer.Ordinal))
                    if (IsProjectFile(file) && Contains(file, texts)) return true;
                if (depth >= MaxDepth) continue;
                foreach (var sub in Safe(() => Directory.EnumerateDirectories(dir)).Order(StringComparer.Ordinal))
                {
                    var name = Path.GetFileName(sub);
                    if (name.StartsWith('.') || SkippedDirectories.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                    if (new DirectoryInfo(sub).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue; // no symlink loops, nothing outside the workspace
                    queue.Enqueue((sub, depth + 1));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return false;
    }

    private static bool IsProjectFile(string path) =>
        path.EndsWith("proj", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".props", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".targets", StringComparison.OrdinalIgnoreCase);

    private static bool Contains(string file, IReadOnlyList<string> texts)
    {
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists || info.Length > MaxFileBytes) return false;
            var content = File.ReadAllText(file);
            return texts.Any(t => content.Contains(t, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static List<string> Safe(Func<IEnumerable<string>> list)
    {
        try { return list().ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }
}
