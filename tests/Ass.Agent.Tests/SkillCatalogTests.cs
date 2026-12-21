using Ass.Agent.Runtime;
using Ass.Agent.Skills;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Agent.Tests;

/// <summary>
/// The catalog behind /skills and /skill: it must list exactly what the agent's own skills source yields (same directories, same
/// trust decision, the harness's own parsing and name rules), under the names <c>load_skill</c> accepts.
/// </summary>
public class SkillCatalogTests
{
    private sealed class MemTrust : ISkillTrustStore
    {
        public HashSet<string> Keys { get; } = [];
        public Task<bool> IsTrustedAsync(string key, CancellationToken ct) => Task.FromResult(Keys.Contains(key));
        public Task TrustAsync(string key, CancellationToken ct) { Keys.Add(key); return Task.CompletedTask; }
    }

    private sealed class Prompt(bool answer) : ISkillTrustPrompt
    {
        public int Asked { get; private set; }
        public ValueTask<bool> ConfirmAsync(SkillTrustRequest r, CancellationToken ct) { Asked++; return new(answer); }
    }

    /// <summary>A user directory, a solution root and a third directory for the agent's own files, so nothing lands in the first two.</summary>
    private sealed class Dirs : IDisposable
    {
        private readonly TempDir _user = new(), _root = new(), _agent = new();
        public string User => _user.Path;
        public string Root => _root.Path;
        public string Project => Path.Combine(_root.Path, ".ass", "skills");
        public MemTrust Trust { get; } = new();
        public SkillCatalog Catalog { get; } = new();

        public async Task<SkillCatalogSnapshot> ReadAsync(bool trust = true, bool withUser = true)
        {
            var provider = new SkillsSourceProvider(new Sha256SkillSetHasher(), Trust, new Prompt(trust), NullLoggerFactory.Instance);
            var result = await provider.BuildAsync(withUser ? User : null, Root, default);
            return await Catalog.BindAsync(result, Harness.BuildAgent(new FakeChatClient(), _agent.Path, []), default);
        }

        public void Dispose() { _user.Dispose(); _root.Dispose(); _agent.Dispose(); }
    }

    private static string Skill(string skillsDir, string name, string description = "A test skill", string body = "do things")
    {
        var d = Path.Combine(skillsDir, name);
        Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, "SKILL.md"), $"---\nname: {name}\ndescription: {description}\n---\n{body}\n");
        return d;
    }

    private static void Raw(string skillsDir, string directory, string content)
    {
        var d = Path.Combine(skillsDir, directory);
        Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, "SKILL.md"), content);
    }

    [Fact]
    public void Before_any_agent_exists_the_catalog_is_empty()
    {
        var catalog = new SkillCatalog();

        Assert.Empty(catalog.Current.Skills);
        Assert.Equal(ProjectSkillsStatus.NoProjectSkills, catalog.Current.ProjectStatus);
    }

    [Fact]
    public async Task Refresh_without_an_agent_reads_nothing()
    {
        var catalog = new SkillCatalog();

        Assert.Same(catalog.Current, await catalog.RefreshAsync(default));
    }

    [Fact]
    public async Task User_skills_are_listed_with_name_description_origin_and_directory()
    {
        using var dirs = new Dirs();
        var beta = Skill(dirs.User, "beta", "Second one");
        Skill(dirs.User, "alpha", "First one");

        var snapshot = await dirs.ReadAsync();

        Assert.Equal(["alpha", "beta"], snapshot.Skills.Select(s => s.Name));
        var listed = snapshot.Skills[1];
        Assert.Equal("Second one", listed.Description);
        Assert.Equal(SkillOrigin.User, listed.Origin);
        Assert.Equal(beta, listed.Directory);
        Assert.Equal(ProjectSkillsStatus.NoProjectSkills, snapshot.ProjectStatus);
        Assert.Equal(dirs.User, snapshot.UserDirectory);
        Assert.Equal(dirs.Project, snapshot.ProjectDirectory);
        Assert.Null(snapshot.Problem);
        Assert.Same(snapshot, dirs.Catalog.Current);
    }

    [Fact]
    public async Task Project_skills_appear_once_the_set_is_trusted_by_prompt_and_stay_when_trust_is_remembered()
    {
        using var dirs = new Dirs();
        Skill(dirs.Project, "proj");

        var asked = await dirs.ReadAsync(trust: true);
        var remembered = await dirs.ReadAsync(trust: false);   // the prompt would decline, but it is not asked again

        Assert.Equal(ProjectSkillsStatus.TrustedByPrompt, asked.ProjectStatus);
        Assert.Equal(ProjectSkillsStatus.Trusted, remembered.ProjectStatus);
        foreach (var snapshot in new[] { asked, remembered })
        {
            var skill = Assert.Single(snapshot.Skills);
            Assert.Equal("proj", skill.Name);
            Assert.Equal(SkillOrigin.Project, skill.Origin);
        }
    }

    [Fact]
    public async Task Declined_project_skills_are_not_listed_but_user_skills_are()
    {
        using var dirs = new Dirs();
        Skill(dirs.User, "mine");
        Skill(dirs.Project, "theirs");

        var snapshot = await dirs.ReadAsync(trust: false);

        Assert.Equal(ProjectSkillsStatus.Declined, snapshot.ProjectStatus);
        Assert.Equal(["mine"], snapshot.Skills.Select(s => s.Name));
        Assert.Null(snapshot.Find("theirs"));
    }

    [Fact]
    public async Task Project_skills_that_leave_the_solution_directory_are_rejected_and_not_listed()
    {
        if (OperatingSystem.IsWindows()) return;
        using var dirs = new Dirs();
        using var outside = new TempDir();
        Skill(outside.Path, "evil");
        Directory.CreateDirectory(Path.Combine(dirs.Root, ".ass"));
        Directory.CreateSymbolicLink(dirs.Project, outside.Path);

        var snapshot = await dirs.ReadAsync(trust: true);

        Assert.Equal(ProjectSkillsStatus.RejectedOutsideRoot, snapshot.ProjectStatus);
        Assert.Empty(snapshot.Skills);
    }

    [Fact]
    public async Task One_link_out_of_the_solution_directory_rejects_the_whole_project_set()
    {
        if (OperatingSystem.IsWindows()) return;
        using var dirs = new Dirs();
        using var outside = new TempDir();
        Skill(dirs.Project, "honest");
        Directory.CreateSymbolicLink(Path.Combine(dirs.Project, "evil"), Skill(outside.Path, "evil"));

        var snapshot = await dirs.ReadAsync(trust: true);

        Assert.Equal(ProjectSkillsStatus.RejectedOutsideRoot, snapshot.ProjectStatus);
        Assert.Empty(snapshot.Skills);
    }

    [Fact]
    public async Task A_skill_directory_that_is_a_link_is_not_listed_because_the_harness_does_not_follow_links()
    {
        if (OperatingSystem.IsWindows()) return;
        using var dirs = new Dirs();
        using var elsewhere = new TempDir();
        Skill(dirs.User, "real");
        Directory.CreateSymbolicLink(Path.Combine(dirs.User, "linked"), Skill(elsewhere.Path, "linked"));
        // inside the solution directory the confinement check passes, and the harness still does not follow the link
        Directory.CreateSymbolicLink(Path.Combine(Directory.CreateDirectory(dirs.Project).FullName, "inner"), Skill(Path.Combine(dirs.Root, "docs"), "inner"));
        Skill(dirs.Project, "plain");

        var snapshot = await dirs.ReadAsync(trust: true);

        Assert.Equal(ProjectSkillsStatus.TrustedByPrompt, snapshot.ProjectStatus);
        Assert.Equal(["plain", "real"], snapshot.Skills.Select(s => s.Name));
    }

    [Fact]
    public async Task A_skill_file_that_is_a_link_is_not_listed()
    {
        if (OperatingSystem.IsWindows()) return;
        using var dirs = new Dirs();
        using var elsewhere = new TempDir();
        var target = Path.Combine(Skill(elsewhere.Path, "linked"), "SKILL.md");
        File.CreateSymbolicLink(Path.Combine(Directory.CreateDirectory(Path.Combine(dirs.User, "linked")).FullName, "SKILL.md"), target);

        Assert.Empty((await dirs.ReadAsync()).Skills);
    }

    [Fact]
    public async Task Of_a_user_and_a_project_skill_with_one_name_the_user_one_is_listed_and_is_the_one_load_skill_returns()
    {
        using var dirs = new Dirs();
        using var agentDir = new TempDir();
        Skill(dirs.User, "same", "from the user", body: "USER-BODY-1");
        Skill(dirs.Project, "same", "from the project", body: "PROJECT-BODY-2");
        var provider = new SkillsSourceProvider(new Sha256SkillSetHasher(), dirs.Trust, new Prompt(true), NullLoggerFactory.Instance);
        var result = await provider.BuildAsync(dirs.User, dirs.Root, default);
        var client = new FakeChatClient().Call("load_skill", new Dictionary<string, object?> { ["skillName"] = "same" }).Say("done");
        var options = HarnessAgentFactory.BuildOptions(new AssSettings { Provider = "fake", Model = "m" }, agentDir.Path, null, [], result.Source);
        var agent = client.AsHarnessAgent(options, NullLoggerFactory.Instance, new ServiceCollection().BuildServiceProvider());

        var snapshot = await dirs.Catalog.BindAsync(result, agent, default);

        var listed = Assert.Single(snapshot.Skills);
        Assert.Equal(SkillOrigin.User, listed.Origin);
        Assert.Equal("from the user", listed.Description);

        // what the harness does with that name: the first skill of the aggregated source, the user's
        var session = await agent.CreateSessionAsync();
        var reply = await agent.RunAsync("go", session);
        var approval = reply.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>().Single();
        await agent.RunAsync(new ChatMessage(ChatRole.User, [approval.CreateResponse(true)]), session);
        var loaded = string.Join("\n", client.Requests[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result?.ToString()));
        Assert.Contains("USER-BODY-1", loaded);
        Assert.DoesNotContain("PROJECT-BODY-2", loaded);
    }

    [Theory]
    [InlineData("no front matter at all\n")]
    [InlineData("---\nname: broken\n")]                                     // front matter never closed
    [InlineData("---\ndescription: has no name\n---\nbody\n")]
    [InlineData("---\nname: broken\n---\nbody\n")]                          // no description
    [InlineData("---\nname: other-name\ndescription: x\n---\nbody\n")]      // name is not the directory name
    [InlineData("---\nname: Broken\ndescription: x\n---\nbody\n")]          // upper case is not a valid skill name
    [InlineData("---\nname: broken_skill\ndescription: x\n---\nbody\n")]
    [InlineData("")]
    public async Task A_skill_the_harness_rejects_is_not_listed(string content)
    {
        using var dirs = new Dirs();
        Raw(dirs.User, "broken", content);
        Skill(dirs.User, "fine");

        var snapshot = await dirs.ReadAsync();

        Assert.Equal(["fine"], snapshot.Skills.Select(s => s.Name));
    }

    [Theory]
    [InlineData("Upper")]
    [InlineData("with_underscore")]
    [InlineData("with space")]
    [InlineData("-leading")]
    [InlineData("double--hyphen")]
    public async Task A_directory_name_that_is_not_a_valid_skill_name_is_not_listed(string name)
    {
        using var dirs = new Dirs();
        Skill(dirs.User, name);
        Skill(dirs.User, "ok-1");

        Assert.Equal(["ok-1"], (await dirs.ReadAsync()).Skills.Select(s => s.Name));
    }

    [Fact]
    public async Task An_oversized_skill_file_is_listed_because_the_harness_loads_it_too()
    {
        using var dirs = new Dirs();
        Skill(dirs.User, "huge", "Big body", body: new string('x', 2_000_000));
        Raw(dirs.User, "wordy", $"---\nname: wordy\ndescription: {new string('d', 1025)}\n---\nbody\n");   // the harness caps the description at 1024

        var snapshot = await dirs.ReadAsync();

        var listed = Assert.Single(snapshot.Skills);
        Assert.Equal("huge", listed.Name);
        Assert.Equal("Big body", listed.Description);
    }

    [Fact]
    public async Task Skills_are_found_up_to_two_directories_below_the_skills_directory()
    {
        using var dirs = new Dirs();
        Skill(Path.Combine(dirs.User, "group"), "nested");
        Skill(Path.Combine(dirs.User, "a", "b"), "too-deep");

        Assert.Equal(["nested"], (await dirs.ReadAsync()).Skills.Select(s => s.Name));
    }

    [Fact]
    public async Task Without_any_skills_directory_the_catalog_is_empty_and_says_where_skills_would_live()
    {
        using var dirs = new Dirs();
        var missing = Path.Combine(dirs.User, "not-there");
        var provider = new SkillsSourceProvider(new Sha256SkillSetHasher(), dirs.Trust, new Prompt(true), NullLoggerFactory.Instance);
        var result = await provider.BuildAsync(missing, dirs.Root, default);

        var snapshot = await dirs.Catalog.BindAsync(result, Harness.BuildAgent(new FakeChatClient(), dirs.User, []), default);

        Assert.Null(result.Source);
        Assert.Empty(snapshot.Skills);
        Assert.Equal(ProjectSkillsStatus.NoProjectSkills, snapshot.ProjectStatus);
        Assert.Equal(missing, snapshot.UserDirectory);
        Assert.Equal(dirs.Project, snapshot.ProjectDirectory);
    }

    [Fact]
    public async Task Without_a_user_directory_only_project_skills_are_listed()
    {
        using var dirs = new Dirs();
        Skill(dirs.User, "ignored");
        Skill(dirs.Project, "proj");

        var snapshot = await dirs.ReadAsync(withUser: false);

        Assert.Equal(["proj"], snapshot.Skills.Select(s => s.Name));
        Assert.Null(snapshot.UserDirectory);
    }

    [Fact]
    public async Task Refresh_follows_the_agent_a_new_skill_in_a_loaded_directory_appears_a_new_directory_does_not()
    {
        using var dirs = new Dirs();
        Skill(dirs.User, "first");
        await dirs.ReadAsync();

        Skill(dirs.User, "second");
        Skill(dirs.Project, "late");   // the project directory did not exist when the agent was built: never trusted, never read
        Assert.Equal(["first"], dirs.Catalog.Current.Skills.Select(s => s.Name));   // Current does no I/O
        var refreshed = await dirs.Catalog.RefreshAsync(default);

        Assert.Equal(["first", "second"], refreshed.Skills.Select(s => s.Name));
        Assert.Same(refreshed, dirs.Catalog.Current);
        Assert.Equal(ProjectSkillsStatus.NoProjectSkills, refreshed.ProjectStatus);
    }

    [Fact]
    public async Task A_removed_skill_disappears_on_refresh_and_a_removed_directory_leaves_an_empty_list()
    {
        using var dirs = new Dirs();
        var gone = Skill(dirs.User, "gone");
        Skill(dirs.User, "kept");
        await dirs.ReadAsync();

        Directory.Delete(gone, true);
        Assert.Equal(["kept"], (await dirs.Catalog.RefreshAsync(default)).Skills.Select(s => s.Name));

        Directory.Delete(dirs.User, true);
        var empty = await dirs.Catalog.RefreshAsync(default);
        Assert.Empty(empty.Skills);
        Assert.Null(empty.Problem);
    }

    [Fact]
    public async Task Find_ignores_case_and_returns_the_canonical_name()
    {
        using var dirs = new Dirs();
        Skill(dirs.User, "review-pr");

        var snapshot = await dirs.ReadAsync();

        Assert.Equal("review-pr", snapshot.Find("Review-PR")!.Name);
        Assert.Null(snapshot.Find("review"));
        Assert.Null(snapshot.Find(""));
    }

    [Fact]
    public async Task The_agent_factory_binds_the_catalog_to_the_sources_of_the_agent_it_builds()
    {
        using var dirs = new Dirs();
        Skill(dirs.User, "from-factory");
        var services = new ServiceCollection();
        services.AddSingleton<ISettingsProvider>(new NullSettings());
        services.AddSingleton<ISessionStore, MemorySessionStore>();
        services.AddSingleton<IProjectMemory>(new NoMemory());
        services.AddSingleton<ISkillTrustStore>(dirs.Trust);
        services.AddSingleton<IWorkspaceRoot>(new Root(dirs.Root));
        services.AddAgent(dirs.User);
        await using var sp = services.BuildServiceProvider();
        var catalog = sp.GetRequiredService<ISkillCatalog>();
        Assert.Empty(catalog.Current.Skills);

        await sp.GetRequiredService<IHarnessAgentFactory>().CreateAsync(new FakeChatClient(), new AssSettings { Provider = "fake", Model = "m" }, [], default);

        Assert.Equal(["from-factory"], catalog.Current.Skills.Select(s => s.Name));
    }

    private sealed class NullSettings : ISettingsProvider
    {
        public Task<AssSettings> LoadAsync(CancellationToken ct) => Task.FromResult(new AssSettings());
        public Task SaveSettingAsync(string key, object? value, CancellationToken ct) => Task.CompletedTask;
        public Task RememberGitInitDeclinedAsync(string rootPath, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NoMemory : IProjectMemory
    {
        public Task<string?> LoadAsync(CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class Root(string path) : IWorkspaceRoot
    {
        public string RootPath => path;
        public Ass.Domain.Common.Result<string> Resolve(string p) => throw new NotSupportedException();
        public string ToRelative(string absolutePath) => throw new NotSupportedException();
    }

    // ---- the message that runs a skill ----

    private static readonly SkillInfo Review = new("review-pr", "Reviews", SkillOrigin.User, "/s/review-pr");

    [Fact]
    public void Prompt_with_a_request_names_the_skill_and_the_tool_and_ends_with_the_request_verbatim()
    {
        const string request = "  PR #12  \"keep  spacing\" -v /path\nsecond line ";

        var prompt = SkillInvocation.BuildPrompt(Review, request);

        Assert.Equal(
            "Use the skill \"review-pr\" for the user's request below: first call load_skill with skillName \"review-pr\", then follow its instructions. " +
            "Everything after the next blank line is the user's request, verbatim.\n\n" + request,
            prompt);
        Assert.True(prompt.Length - request.Length < 300);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \n ")]
    public void Prompt_without_a_request_applies_the_skill_to_the_current_task(string? request)
    {
        var prompt = SkillInvocation.BuildPrompt(Review, request);

        Assert.Equal(
            "Use the skill \"review-pr\": first call load_skill with skillName \"review-pr\", then follow its instructions. " +
            "The user gave no further request: apply the skill to the current conversation and task.",
            prompt);
        Assert.True(prompt.Length < 300);
    }
}
