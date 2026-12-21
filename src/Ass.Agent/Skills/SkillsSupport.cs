using System.Security.Cryptography;
using System.Text;
using Ass.Application.Abstractions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging;

namespace Ass.Agent.Skills;

/// <summary>Deterministic content hash of a skill directory. Same algorithm as the Persistence project's SkillSetHasher.</summary>
public interface ISkillSetHasher { string Compute(string directory); }

internal sealed class Sha256SkillSetHasher : ISkillSetHasher
{
    public string Compute(string directory)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (Directory.Exists(directory))
        {
            var files = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Select(f => (Full: f, Rel: Path.GetRelativePath(directory, f).Replace('\\', '/')))
                .OrderBy(x => x.Rel, StringComparer.Ordinal);
            foreach (var (full, rel) in files)
            {
                var content = File.ReadAllBytes(full);
                sha.AppendData(Encoding.UTF8.GetBytes(rel));
                sha.AppendData([0]);
                sha.AppendData(BitConverter.GetBytes((long)content.Length));
                sha.AppendData(content);
            }
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }
}

public sealed record SkillTrustRequest(string Directory, string TrustKey, IReadOnlyList<string> SkillNames);

/// <summary>UI abstraction: asks the user whether skills from the project may be loaded (FR-H2b).</summary>
public interface ISkillTrustPrompt
{
    ValueTask<bool> ConfirmAsync(SkillTrustRequest request, CancellationToken ct);
}

public enum ProjectSkillsStatus { NoProjectSkills, Trusted, TrustedByPrompt, Declined, RejectedOutsideRoot }

/// <summary>One directory the agent's skills source reads, with the source object that reads it.</summary>
public sealed record SkillsSourcePart(SkillOrigin Origin, string Directory, AgentSkillsSource Source);

/// <param name="Source">What the harness gets: the single part, or the parts aggregated in order; null when there is none.</param>
public sealed record SkillsSourceResult(AgentSkillsSource? Source, ProjectSkillsStatus ProjectStatus)
{
    /// <summary>
    /// The sources behind <see cref="Source"/>, user first: the very objects the agent reads, so that the skill catalog
    /// (<see cref="ISkillCatalog"/>) lists what the agent can load and nothing else.
    /// </summary>
    public IReadOnlyList<SkillsSourcePart> Parts { get; init; } = [];
    public string? UserDirectory { get; init; }
    public string? ProjectDirectory { get; init; }
}

/// <summary>Builds an explicit skills source (FR-H2a); never falls back to cwd discovery.</summary>
internal sealed class SkillsSourceProvider(
    ISkillSetHasher hasher,
    ISkillTrustStore trustStore,
    ISkillTrustPrompt prompt,
    ILoggerFactory loggerFactory)
{
    public async Task<SkillsSourceResult> BuildAsync(string? userSkillsDir, string workspaceRoot, CancellationToken ct)
    {
        var parts = new List<SkillsSourcePart>();
        if (!string.IsNullOrWhiteSpace(userSkillsDir) && Directory.Exists(userSkillsDir))
            parts.Add(new SkillsSourcePart(SkillOrigin.User, userSkillsDir, CreateSource(userSkillsDir)));

        var status = ProjectSkillsStatus.NoProjectSkills;
        var projectDir = Path.Combine(Path.GetFullPath(workspaceRoot), ".ass", "skills");
        if (Directory.Exists(projectDir))
        {
            if (!IsInsideRoot(projectDir, workspaceRoot))
                status = ProjectSkillsStatus.RejectedOutsideRoot;
            else if (ListSkillNames(projectDir) is { Count: > 0 } names)
            {
                var key = $"{projectDir}#{hasher.Compute(projectDir)}";
                if (await trustStore.IsTrustedAsync(key, ct).ConfigureAwait(false))
                    status = ProjectSkillsStatus.Trusted;
                else if (await prompt.ConfirmAsync(new SkillTrustRequest(projectDir, key, names), ct).ConfigureAwait(false))
                {
                    await trustStore.TrustAsync(key, ct).ConfigureAwait(false);
                    status = ProjectSkillsStatus.TrustedByPrompt;
                }
                else status = ProjectSkillsStatus.Declined;

                if (status is ProjectSkillsStatus.Trusted or ProjectSkillsStatus.TrustedByPrompt)
                    parts.Add(new SkillsSourcePart(SkillOrigin.Project, projectDir, CreateSource(projectDir)));
            }
        }

        AgentSkillsSource? source = parts.Count switch { 0 => null, 1 => parts[0].Source, _ => new AggregatingAgentSkillsSource(parts.Select(p => p.Source)) };
        return new SkillsSourceResult(source, status)
        {
            Parts = parts,
            UserDirectory = string.IsNullOrWhiteSpace(userSkillsDir) ? null : userSkillsDir,
            ProjectDirectory = projectDir,
        };
    }

    // No script runner: skill scripts cannot be executed at all (FR-H2c: a skill cannot extend its own permissions).
    private AgentFileSkillsSource CreateSource(string dir) =>
        new(dir, scriptRunner: null!, options: null!, loggerFactory);

    private static List<string> ListSkillNames(string dir) =>
        Directory.EnumerateFiles(dir, "SKILL.md", SearchOption.AllDirectories)
            .Select(f => Path.GetFileName(Path.GetDirectoryName(f)!)!)
            .Order(StringComparer.Ordinal).ToList();

    /// <summary>
    /// FR-H2c: every part of the skills tree (the .ass directory, the skills directory, each subdirectory and each file)
    /// must resolve inside the workspace. A link that leaves it makes the whole set unusable.
    /// </summary>
    private static bool IsInsideRoot(string dir, string root)
    {
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        bool Inside(FileSystemInfo entry)
        {
            var real = entry.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? entry.FullName;
            return (Path.TrimEndingDirectorySeparator(Path.GetFullPath(real)) + Path.DirectorySeparatorChar).StartsWith(rootFull, StringComparison.Ordinal);
        }
        var parent = new DirectoryInfo(dir).Parent; // .ass
        if (parent is not null && !Inside(parent)) return false;
        if (!Inside(new DirectoryInfo(dir))) return false;
        foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
            if (!Inside(entry)) return false;
        return true;
    }
}
