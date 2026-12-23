using Ass.Application.Abstractions;
using Ass.Application.Models;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

/// <summary>
/// Optional tool groups. A group that cannot work in the workspace is left out of the agent, because every tool definition is sent with
/// every model request. The matching prompt sections follow the same switches.
/// </summary>
public sealed record ToolFeatures(bool KnowledgeBase, bool OpenSpec)
{
    public static ToolFeatures All { get; } = new(true, true);

    /// <summary>The features implied by a tool list (a feature is on when at least one of its tools is present).</summary>
    public static ToolFeatures FromTools(IEnumerable<AITool> tools)
    {
        var names = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        return new ToolFeatures(ToolNames.KnowledgeAll.Any(names.Contains), ToolNames.OpenSpecAll.Any(names.Contains));
    }

    /// <summary>True when the tool belongs to a group that is switched off.</summary>
    public bool Excludes(string toolName) =>
        (!KnowledgeBase && ToolNames.KnowledgeAll.Contains(toolName)) ||
        (!OpenSpec && ToolNames.OpenSpecAll.Contains(toolName));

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
/// knowledge-base tools when Ass:KnowledgeBasePath is set, OpenSpec tools when the openspec/ directory exists.
/// The decision is made when the agent is built; adding openspec/ later takes effect in the next session.
/// </summary>
internal sealed class WorkspaceToolFeatureDetector(IWorkspaceRoot workspace) : IToolFeatureDetector
{
    public ToolFeatures Detect(AssSettings settings) => Detect(workspace.RootPath, settings);

    internal static ToolFeatures Detect(string root, AssSettings settings) => new(
        KnowledgeBase: !string.IsNullOrWhiteSpace(settings.KnowledgeBasePath),
        OpenSpec: Directory.Exists(Path.Combine(root, "openspec")));
}
