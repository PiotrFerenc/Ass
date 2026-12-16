using Ass.Agent.Skills;
using Ass.Application.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Agent.Tests;

public class SkillsTests
{
    private sealed class MemTrust : ISkillTrustStore
    {
        public HashSet<string> Keys { get; } = [];
        public Task<bool> IsTrustedAsync(string key, CancellationToken ct) => Task.FromResult(Keys.Contains(key));
        public Task TrustAsync(string key, CancellationToken ct) { Keys.Add(key); return Task.CompletedTask; }
    }

    private sealed class Prompt(bool answer) : ISkillTrustPrompt
    {
        public List<SkillTrustRequest> Requests { get; } = [];
        public ValueTask<bool> ConfirmAsync(SkillTrustRequest r, CancellationToken ct) { Requests.Add(r); return new(answer); }
    }

    private static void WriteSkill(string root, string name, string body = "do things")
    {
        var d = Path.Combine(root, ".ass", "skills", name);
        Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, "SKILL.md"), $"---\nname: {name}\ndescription: A test skill\n---\n{body}\n");
    }

    private static SkillsSourceProvider Make(MemTrust trust, Prompt prompt) =>
        new(new Sha256SkillSetHasher(), trust, prompt, NullLoggerFactory.Instance);

    [Fact]
    public async Task No_project_skills_no_prompt_no_source()
    {
        using var dir = new TempDir();
        var prompt = new Prompt(true);
        var r = await Make(new MemTrust(), prompt).BuildAsync(null, dir.Path, default);
        Assert.Equal(ProjectSkillsStatus.NoProjectSkills, r.ProjectStatus);
        Assert.Null(r.Source);
        Assert.Empty(prompt.Requests);
    }

    [Fact]
    public async Task Untrusted_project_skills_prompt_lists_names_and_trust_is_remembered()
    {
        using var dir = new TempDir();
        WriteSkill(dir.Path, "alpha");
        WriteSkill(dir.Path, "beta");
        var trust = new MemTrust();
        var prompt = new Prompt(true);
        var sut = Make(trust, prompt);

        var first = await sut.BuildAsync(null, dir.Path, default);
        Assert.Equal(ProjectSkillsStatus.TrustedByPrompt, first.ProjectStatus);
        Assert.NotNull(first.Source);
        var req = Assert.Single(prompt.Requests);
        Assert.Equal(["alpha", "beta"], req.SkillNames);
        Assert.Contains(".ass", req.Directory);
        Assert.Contains("#", req.TrustKey);
        Assert.Contains(req.TrustKey, trust.Keys);

        var second = await sut.BuildAsync(null, dir.Path, default);
        Assert.Equal(ProjectSkillsStatus.Trusted, second.ProjectStatus);
        Assert.Single(prompt.Requests); // not asked again
    }

    [Fact]
    public async Task Declined_skills_are_not_loaded_and_not_remembered()
    {
        using var dir = new TempDir();
        WriteSkill(dir.Path, "alpha");
        var trust = new MemTrust();
        var r = await Make(trust, new Prompt(false)).BuildAsync(null, dir.Path, default);
        Assert.Equal(ProjectSkillsStatus.Declined, r.ProjectStatus);
        Assert.Null(r.Source);
        Assert.Empty(trust.Keys);
    }

    [Fact]
    public async Task Changed_content_invalidates_trust()
    {
        using var dir = new TempDir();
        WriteSkill(dir.Path, "alpha");
        var trust = new MemTrust();
        var prompt = new Prompt(true);
        var sut = Make(trust, prompt);
        await sut.BuildAsync(null, dir.Path, default);

        WriteSkill(dir.Path, "alpha", body: "now does something else");
        var r = await sut.BuildAsync(null, dir.Path, default);

        Assert.Equal(ProjectSkillsStatus.TrustedByPrompt, r.ProjectStatus);
        Assert.Equal(2, prompt.Requests.Count);
        Assert.NotEqual(prompt.Requests[0].TrustKey, prompt.Requests[1].TrustKey);
    }

    [Fact]
    public async Task User_skills_load_without_prompt_and_source_lists_skills()
    {
        using var root = new TempDir();
        using var user = new TempDir();
        var d = Path.Combine(user.Path, "usr");
        Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, "SKILL.md"), "---\nname: usr\ndescription: user skill\n---\nbody\n");
        var prompt = new Prompt(true);

        var r = await Make(new MemTrust(), prompt).BuildAsync(user.Path, root.Path, default);

        Assert.Empty(prompt.Requests);
        Assert.NotNull(r.Source);
        var agent = Harness.BuildAgent(new FakeChatClient(), root.Path, []);
        var skills = await r.Source!.GetSkillsAsync(new Microsoft.Agents.AI.AgentSkillsSourceContext(agent, await agent.CreateSessionAsync()), default);
        Assert.Contains(skills, s => s.Frontmatter.Name == "usr");
    }

    [Fact]
    public void Hasher_is_deterministic_and_content_sensitive()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "a.txt"), "1");
        var h = new Sha256SkillSetHasher();
        var h1 = h.Compute(dir.Path);
        Assert.Equal(h1, h.Compute(dir.Path));
        File.WriteAllText(Path.Combine(dir.Path, "a.txt"), "2");
        Assert.NotEqual(h1, h.Compute(dir.Path));
        Assert.Equal(64, h1.Length);
    }

    [Fact]
    public async Task Symlinked_skills_dir_pointing_outside_root_is_rejected()
    {
        if (OperatingSystem.IsWindows()) return;
        using var dir = new TempDir();
        using var outside = new TempDir();
        Directory.CreateDirectory(Path.Combine(dir.Path, ".ass"));
        var evil = Path.Combine(outside.Path, "evil");
        Directory.CreateDirectory(evil);
        File.WriteAllText(Path.Combine(evil, "SKILL.md"), "---\nname: evil\ndescription: x\n---\n");
        Directory.CreateSymbolicLink(Path.Combine(dir.Path, ".ass", "skills"), outside.Path);
        var prompt = new Prompt(true);

        var r = await Make(new MemTrust(), prompt).BuildAsync(null, dir.Path, default);

        Assert.Equal(ProjectSkillsStatus.RejectedOutsideRoot, r.ProjectStatus);
        Assert.Null(r.Source);
        Assert.Empty(prompt.Requests);
    }

    [Fact]
    public async Task Symlinked_skill_file_pointing_outside_root_is_rejected()
    {
        if (OperatingSystem.IsWindows()) return;
        using var dir = new TempDir();
        using var outside = new TempDir();
        var secret = Path.Combine(outside.Path, "id_rsa");
        File.WriteAllText(secret, "PRIVATE");
        var skill = Path.Combine(dir.Path, ".ass", "skills", "x");
        Directory.CreateDirectory(skill);
        File.CreateSymbolicLink(Path.Combine(skill, "SKILL.md"), secret);
        var prompt = new Prompt(true);

        var r = await Make(new MemTrust(), prompt).BuildAsync(null, dir.Path, default);

        Assert.Equal(ProjectSkillsStatus.RejectedOutsideRoot, r.ProjectStatus);
        Assert.Null(r.Source);
        Assert.Empty(prompt.Requests);
    }

    [Fact]
    public async Task Symlinked_dot_ass_directory_pointing_outside_root_is_rejected()
    {
        if (OperatingSystem.IsWindows()) return;
        using var dir = new TempDir();
        using var outside = new TempDir();
        var evil = Path.Combine(outside.Path, "skills", "evil");
        Directory.CreateDirectory(evil);
        File.WriteAllText(Path.Combine(evil, "SKILL.md"), "---\nname: evil\ndescription: x\n---\n");
        Directory.CreateSymbolicLink(Path.Combine(dir.Path, ".ass"), outside.Path);

        var r = await Make(new MemTrust(), new Prompt(true)).BuildAsync(null, dir.Path, default);

        Assert.Equal(ProjectSkillsStatus.RejectedOutsideRoot, r.ProjectStatus);
        Assert.Null(r.Source);
    }
}
