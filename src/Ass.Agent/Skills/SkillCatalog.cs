using Microsoft.Agents.AI;

namespace Ass.Agent.Skills;

public enum SkillOrigin { User, Project }

/// <param name="Name">The name <c>load_skill</c> accepts: the <c>name</c> of the SKILL.md front matter, which the harness requires to equal the directory name.</param>
/// <param name="Description">The <c>description</c> of the front matter, as written (may span lines).</param>
/// <param name="Directory">The skill's own directory; empty when the source does not tell.</param>
public sealed record SkillInfo(string Name, string Description, SkillOrigin Origin, string Directory);

/// <summary>What the agent can load at one moment, plus what the UI needs to explain an empty or shortened list.</summary>
/// <param name="Problem">Set when a skills directory could not be read; its skills are then missing from <paramref name="Skills"/>.</param>
public sealed record SkillCatalogSnapshot(
    IReadOnlyList<SkillInfo> Skills,
    ProjectSkillsStatus ProjectStatus,
    string? UserDirectory,
    string? ProjectDirectory,
    string? Problem = null)
{
    public static SkillCatalogSnapshot Empty { get; } = new([], ProjectSkillsStatus.NoProjectSkills, null, null);

    /// <summary>
    /// The skill of that name, whatever the case of <paramref name="name"/>. The harness only accepts lower-case names, so two skills
    /// can never differ by case alone; the caller must pass <see cref="SkillInfo.Name"/> on, not what the user typed.
    /// </summary>
    public SkillInfo? Find(string name) => Skills.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// The skills the agent of the running session can load with <c>load_skill</c>, for the UI (/skills, /skill, completion).
/// </summary>
public interface ISkillCatalog
{
    /// <summary>The last list read; no I/O (safe to call per keystroke). Empty until an agent was created.</summary>
    SkillCatalogSnapshot Current { get; }

    /// <summary>Reads the list again from the agent's own skills sources and makes it <see cref="Current"/>.</summary>
    Task<SkillCatalogSnapshot> RefreshAsync(CancellationToken ct);
}

/// <summary>
/// Asks the very source objects that were handed to the harness, so there is no second discovery that could disagree with the
/// agent's: which directories are read, the trust decision for project skills and the confinement checks are those of
/// <see cref="SkillsSourceProvider"/>; front-matter parsing, the name rules and the handling of links are the harness's own.
/// <para>
/// The harness (1.29.0) wraps an explicit source in neither a cache nor a de-duplicator: it asks the source again on every agent
/// run, and <c>load_skill</c> takes the first skill whose name equals the argument. So the list here is read again on demand, and of
/// two skills with one name the first (user before project) is the one shown.
/// </para>
/// </summary>
internal sealed class SkillCatalog : ISkillCatalog
{
    private sealed record Binding(SkillsSourceResult Result, AIAgent Agent);

    private volatile Binding? _binding;
    private volatile SkillCatalogSnapshot _current = SkillCatalogSnapshot.Empty;

    public SkillCatalogSnapshot Current => _current;

    /// <summary>Follows the agent that was just built (startup, /model): from now on its sources are the ones listed.</summary>
    public Task<SkillCatalogSnapshot> BindAsync(SkillsSourceResult result, AIAgent agent, CancellationToken ct)
    {
        _binding = new Binding(result, agent);
        return RefreshAsync(ct);
    }

    public async Task<SkillCatalogSnapshot> RefreshAsync(CancellationToken ct)
    {
        if (_binding is not { } binding) return _current;
        var (result, agent) = binding;
        var skills = new List<SkillInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? problem = null;
        foreach (var part in result.Parts)
        {
            IList<AgentSkill> found;
            try
            {
                // The file source ignores the context; the harness passes the agent and the session of the run.
                found = await part.Source.GetSkillsAsync(new AgentSkillsSourceContext(agent, null), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Whatever stops the source here will stop the agent's own run in the same way and be reported there; the list is
                // an aid and must not be what breaks building the agent.
                problem ??= $"Skills in {part.Directory} could not be read ({ex.GetType().Name}).";
                continue;
            }
            foreach (var skill in found)
            {
                var front = skill.Frontmatter;
                if (!seen.Add(front.Name)) continue;   // load_skill would find the earlier one
                skills.Add(new SkillInfo(front.Name, front.Description, part.Origin, (skill as AgentFileSkill)?.Path ?? ""));
            }
        }
        skills.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        var snapshot = new SkillCatalogSnapshot(skills, result.ProjectStatus, result.UserDirectory, result.ProjectDirectory, problem);
        // A rebind that happened meanwhile (/model) has already published the list of the new agent; do not overwrite it with this one.
        if (ReferenceEquals(_binding, binding)) _current = snapshot;
        return snapshot;
    }
}

/// <summary>The message that makes a turn "run a skill": the model is told to load it and follow it; nothing of the skill is injected here.</summary>
public static class SkillInvocation
{
    /// <param name="skill">From the catalog: its name goes into the text, never what the user typed.</param>
    /// <param name="request">The user's request, verbatim; null or blank when there is none.</param>
    public static string BuildPrompt(SkillInfo skill, string? request) =>
        string.IsNullOrWhiteSpace(request)
            ? $"Use the skill \"{skill.Name}\": first call load_skill with skillName \"{skill.Name}\", then follow its instructions. " +
              "The user gave no further request: apply the skill to the current conversation and task."
            : $"Use the skill \"{skill.Name}\" for the user's request below: first call load_skill with skillName \"{skill.Name}\", then follow its instructions. " +
              $"Everything after the next blank line is the user's request, verbatim.\n\n{request}";
}
