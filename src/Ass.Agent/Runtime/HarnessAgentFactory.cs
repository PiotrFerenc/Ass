using System.Security.Cryptography;
using System.Text;
using Ass.Agent.Prompt;
using Ass.Agent.Skills;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Ass.Agent.Runtime;

public sealed record HarnessAgentBundle(AIAgent Agent, string ConfigHash, ProjectSkillsStatus SkillsStatus);

public interface IHarnessAgentFactory
{
    Task<HarnessAgentBundle> CreateAsync(IChatClient chatClient, AssSettings settings, IEnumerable<AITool> tools, CancellationToken ct);
}

/// <summary>Builds the MAF harness agent (FR-H1, FR-H2) from settings.</summary>
internal sealed class HarnessAgentFactory(
    IWorkspaceRoot workspace,
    IProjectMemory projectMemory,
    SkillsSourceProvider skills,
    ILoggerFactory loggerFactory,
    IServiceProvider services,
    AgentPaths paths,
    AgentFeatureOptions features,
    SkillCatalog? skillCatalog = null) : IHarnessAgentFactory
{
    public async Task<HarnessAgentBundle> CreateAsync(IChatClient chatClient, AssSettings settings, IEnumerable<AITool> tools, CancellationToken ct)
    {
        var toolList = tools.ToList();
        var memoryText = await projectMemory.LoadAsync(ct).ConfigureAwait(false);
        var skillsResult = await skills.BuildAsync(paths.UserSkillsDirectory, workspace.RootPath, ct).ConfigureAwait(false);
        // The prompt sections follow the tool set: a feature whose tools were left out (see ToolFeatures) is not described either.
        var options = BuildOptions(settings, workspace.RootPath, memoryText, toolList, skillsResult.Source, features.EnableCompaction, Tools.ToolFeatures.FromTools(toolList));
        var agent = chatClient.AsHarnessAgent(options, loggerFactory, services);
        // The UI lists and runs skills from the same source objects this agent reads (see SkillCatalog).
        if (skillCatalog is not null) await skillCatalog.BindAsync(skillsResult, agent, ct).ConfigureAwait(false);
        return new HarnessAgentBundle(agent, ComputeConfigHash(settings, toolList), skillsResult.ProjectStatus);
    }

    /// <summary>Pure mapping settings -> options (tested directly).</summary>
    internal static HarnessAgentOptions BuildOptions(AssSettings settings, string root, string? memoryText, IReadOnlyList<AITool> tools, AgentSkillsSource? skillsSource, bool enableCompaction = false, Tools.ToolFeatures? toolFeatures = null)
    {
        var present = toolFeatures ?? Tools.ToolFeatures.All;
        var prompt = SystemPromptBuilder.Build(root, memoryText, features: present);
        // File memory lives under <root>/.ass/memory: stays inside the workspace (SEC-1), is shared by all sessions of the
        // project (durable conventions/decisions) and is easy to git-ignore. The default (cwd/agent-file-memory/<ts>) would
        // write outside our control and create a new folder per run.
        var memoryDir = Path.Combine(Path.GetFullPath(root), ".ass", "memory");
        Directory.CreateDirectory(memoryDir);

        var options = new HarnessAgentOptions
        {
            Name = "Ass",
            Description = "C#/.NET coding agent",
            // The coding prompt replaces the generic harness instructions: it is the single source of behaviour guidance.
            HarnessInstructions = prompt,
            ChatOptions = new ChatOptions { Tools = tools.ToList(), MaxOutputTokens = settings.MaxOutputTokens },
            MaxContextWindowTokens = settings.MaxContextWindowTokens,
            MaxOutputTokens = settings.MaxOutputTokens,
            MaximumIterationsPerRequest = settings.MaximumIterationsPerRequest,
            AgentModeProviderOptions = new AgentModeProviderOptions
            {
                // One prompt per mode, delivered by the mode provider so the system prompt (and its cache) stays identical in both modes.
                Modes =
                [
                    new AgentModeProviderOptions.AgentMode("plan", SystemPromptBuilder.PlanModeFor(present)),
                    new AgentModeProviderOptions.AgentMode("execute", SystemPromptBuilder.ExecuteModeFor(present)),
                ],
                DefaultMode = "plan",
            },
            FileMemoryStore = new FileSystemAgentFileStore(memoryDir),
            // See AgentFeatureOptions.EnableCompaction: MAF 1.29.0 compaction + TodoProvider loses history, so it is opt-in for now.
            DisableCompaction = !enableCompaction,
            DisableWebSearch = true,
            DisableOpenTelemetry = false,
            OpenTelemetrySourceName = "Ass.Agent",
        };
        if (skillsSource is null) options.DisableAgentSkillsProvider = true; // never fall back to cwd discovery (FR-H2a)
        else options.AgentSkillsSource = skillsSource;
        return options;
    }

    internal static string ComputeConfigHash(AssSettings settings, IEnumerable<AITool> tools, string? promptFingerprint = null)
    {
        var names = string.Join(",", tools.Select(t => t.Name).Order(StringComparer.Ordinal));
        var raw = $"{settings.EffectiveProvider}|{settings.Model}|{settings.MaxContextWindowTokens}|{names}|prompt:{promptFingerprint ?? SystemPromptBuilder.ContentFingerprint}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..16].ToLowerInvariant();
    }
}

/// <summary>Where user-level agent data lives.</summary>
public sealed record AgentPaths(string? UserSkillsDirectory);

/// <summary>
/// Feature switches. EnableCompaction defaults to false: with Microsoft.Agents.AI.Harness 1.29.0 the in-loop CompactionProvider drops
/// earlier conversation turns whenever the injected todo-list message is identical to the previous turn's (content-equality
/// de-duplication), i.e. after any turn that made a single model call with an unchanged todo list. Set to true once fixed upstream.
/// </summary>
public sealed record AgentFeatureOptions(bool EnableCompaction = false);
