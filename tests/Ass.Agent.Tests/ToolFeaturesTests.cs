using Ass.Agent.Prompt;
using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tests;

/// <summary>Optional tool groups (EF, knowledge base, OpenSpec, coverage) are only part of the agent when the workspace can use them.</summary>
public class ToolFeaturesTests
{
    private static void Write(string root, string relative, string text)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private const string PlainProject = "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Newtonsoft.Json\" Version=\"13.0.3\" /></ItemGroup></Project>";
    private const string CoverletProject = "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"coverlet.collector\" Version=\"6.0.4\" /></ItemGroup></Project>";
    private const string EfProject = "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Npgsql.EntityFrameworkCore.PostgreSQL\" Version=\"9.0.0\" /></ItemGroup></Project>";

    [Fact]
    public void An_empty_workspace_without_settings_has_none_of_the_optional_groups()
    {
        using var dir = new TempDir();
        Write(dir.Path, "src/App/App.csproj", PlainProject);
        Assert.Equal(new ToolFeatures(false, false, false), WorkspaceToolFeatureDetector.Detect(dir.Path, new AssSettings()));
    }

    [Fact]
    public void Each_group_follows_its_own_fact_of_the_workspace_or_settings()
    {
        using var dir = new TempDir();
        Write(dir.Path, "src/App/App.csproj", PlainProject);
        Assert.True(WorkspaceToolFeatureDetector.Detect(dir.Path, new AssSettings { KnowledgeBasePath = "/docs" }).KnowledgeBase);
        Assert.False(WorkspaceToolFeatureDetector.Detect(dir.Path, new AssSettings { KnowledgeBasePath = "  " }).KnowledgeBase);

        Directory.CreateDirectory(Path.Combine(dir.Path, "openspec"));
        Assert.Equal(new ToolFeatures(false, false, true), WorkspaceToolFeatureDetector.Detect(dir.Path, new AssSettings()));

        Write(dir.Path, "src/Data/Data.csproj", EfProject);
        Assert.Equal(new ToolFeatures(true, false, true), WorkspaceToolFeatureDetector.Detect(dir.Path, new AssSettings()));
    }

    [Theory]
    [InlineData("Directory.Packages.props", "<Project><ItemGroup><PackageVersion Include=\"Microsoft.EntityFrameworkCore.SqlServer\" Version=\"9.0.0\" /></ItemGroup></Project>")]
    [InlineData("deep/a/b/c/Data.fsproj", EfProject)]
    [InlineData(".config/dotnet-tools.json", "{\"tools\":{\"dotnet-ef\":{\"version\":\"9.0.0\"}}}")]
    public void Ef_is_found_in_central_package_files_nested_projects_and_the_tool_manifest(string file, string content)
    {
        using var dir = new TempDir();
        Write(dir.Path, file, content);
        Assert.True(WorkspaceToolFeatureDetector.ReferencesEntityFramework(dir.Path));
    }

    [Theory]
    [InlineData("src/App/bin/Debug/App.csproj")]
    [InlineData("src/App/obj/App.csproj.nuget.g.props")]
    [InlineData("node_modules/x/x.csproj")]
    [InlineData(".git/x.csproj")]
    [InlineData("docs/notes.md")]
    public void Build_output_hidden_directories_and_non_project_files_do_not_count(string file)
    {
        using var dir = new TempDir();
        Write(dir.Path, file, EfProject);
        Assert.False(WorkspaceToolFeatureDetector.ReferencesEntityFramework(dir.Path));
    }

    [Fact]
    public void The_decision_is_the_same_on_every_run_so_the_config_hash_is_stable()
    {
        using var dir = new TempDir();
        Write(dir.Path, "src/Data/Data.csproj", EfProject);
        using var host = new ToolHost();
        var settings = new AssSettings { Provider = "a", Model = "m" };
        string Hash() => HarnessAgentFactory.ComputeConfigHash(settings, WorkspaceToolFeatureDetector.Detect(dir.Path, settings).Select(host.Tools));
        var first = Hash();
        Assert.Equal(first, Hash());
        Assert.Equal(first, Hash());
        Directory.CreateDirectory(Path.Combine(dir.Path, "openspec"));   // a real change of the workspace changes the tool set, hence the hash
        Assert.NotEqual(first, Hash());
    }

    [Fact]
    public void Select_drops_exactly_the_tools_of_the_groups_that_are_off()
    {
        using var host = new ToolHost();
        var none = new ToolFeatures(false, false, false).Select(host.Tools).Select(t => t.Name).ToList();
        Assert.Equal(ToolNames.All.Count - ToolNames.EfAll.Count - ToolNames.KnowledgeAll.Count - ToolNames.OpenSpecAll.Count - ToolNames.CoverageAll.Count, none.Count);
        Assert.DoesNotContain(none, n => n.StartsWith("ef_") || n.StartsWith("knowledge_") || n.StartsWith("openspec_") || n.StartsWith("coverage_"));
        Assert.Contains("read_file", none);
        Assert.Contains("lessons_search", none);

        var efOnly = new ToolFeatures(true, false, false).Select(host.Tools).Select(t => t.Name).ToList();
        Assert.Contains("ef_database_update", efOnly);
        Assert.DoesNotContain("openspec_list", efOnly);
        Assert.DoesNotContain("coverage_run", efOnly);

        var coverageOnly = new ToolFeatures(false, false, false, Coverage: true).Select(host.Tools).Select(t => t.Name).ToList();
        Assert.Equal(none.Count + 3, coverageOnly.Count);
        Assert.Contains("coverage_run", coverageOnly);
        Assert.Contains("coverage_report", coverageOnly);
        Assert.Contains("coverage_diff", coverageOnly);
        Assert.Equal(new ToolFeatures(false, false, false, true), ToolFeatures.FromTools(new ToolFeatures(false, false, false, true).Select(host.Tools)));

        Assert.Equal(host.Tools.Select(t => t.Name), ToolFeatures.All.Select(host.Tools).Select(t => t.Name));   // order preserved
        Assert.Equal(new ToolFeatures(true, false, false), ToolFeatures.FromTools(new ToolFeatures(true, false, false).Select(host.Tools)));
        Assert.Equal(ToolFeatures.All, ToolFeatures.FromTools(host.Tools));
    }

    // ---- coverage group ----

    [Theory]
    [InlineData("tests/App.Tests/App.Tests.csproj", CoverletProject)]
    [InlineData("Directory.Packages.props", "<Project><ItemGroup><PackageVersion Include=\"coverlet.collector\" Version=\"6.0.4\" /></ItemGroup></Project>")]
    [InlineData("tests/T/T.csproj", "<Project><ItemGroup><PackageReference Include=\"Microsoft.CodeCoverage\" Version=\"17.14.1\" /></ItemGroup></Project>")]
    [InlineData("tests/T/T.csproj", "<Project><ItemGroup><PackageReference Include=\"Microsoft.Testing.Extensions.CodeCoverage\" Version=\"17.14.2\" /></ItemGroup></Project>")]
    [InlineData("build/Tests.targets", "<Project><ItemGroup><PackageReference Include=\"COVERLET.Collector\" /></ItemGroup></Project>")]
    public void Coverage_is_on_when_a_project_file_names_a_collector(string file, string content)
    {
        using var dir = new TempDir();
        Write(dir.Path, "src/App/App.csproj", PlainProject);
        Assert.False(WorkspaceToolFeatureDetector.Detect(dir.Path, new AssSettings()).Coverage);
        Write(dir.Path, file, content);
        Assert.Equal(new ToolFeatures(false, false, false, true), WorkspaceToolFeatureDetector.Detect(dir.Path, new AssSettings()));
    }

    [Theory]
    [InlineData("tests/T/bin/Debug/T.csproj")]
    [InlineData("tests/T/obj/T.csproj.nuget.g.props")]
    [InlineData("docs/coverage.md")]
    [InlineData("tests/T/TestResults/x.props")]
    public void A_collector_named_in_build_output_or_documents_does_not_count(string file)
    {
        using var dir = new TempDir();
        Write(dir.Path, file, CoverletProject);
        Assert.False(WorkspaceToolFeatureDetector.ReferencesCoverageCollector(dir.Path));
    }

    [Fact]
    public void The_coverage_decision_is_stable_and_changes_the_config_hash_only_with_the_workspace()
    {
        using var dir = new TempDir();
        Write(dir.Path, "src/App/App.csproj", PlainProject);
        using var host = new ToolHost();
        var settings = new AssSettings { Provider = "a", Model = "m" };
        string Hash() => HarnessAgentFactory.ComputeConfigHash(settings, WorkspaceToolFeatureDetector.Detect(dir.Path, settings).Select(host.Tools));
        var without = Hash();
        Assert.Equal(without, Hash());
        Write(dir.Path, "tests/App.Tests/App.Tests.csproj", CoverletProject);
        var with = Hash();
        Assert.NotEqual(without, with);
        Assert.Equal(with, Hash());
        Assert.Equal(with, Hash());
    }

    [Fact]
    public void The_coverage_prompt_section_exists_only_with_the_tools_and_is_short()
    {
        var with = SystemPromptBuilder.Build("/repo", null, "x", new ToolFeatures(false, false, false, true));
        var without = SystemPromptBuilder.Build("/repo", null, "x", new ToolFeatures(true, true, true, false));
        Assert.Contains("# Test coverage", with);
        Assert.Contains("coverage_run", with);
        Assert.Contains("coverage_diff", with);
        Assert.DoesNotContain("coverage", without, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<!--", with);
        Assert.DoesNotContain("\n\n\n", with + without);

        var section = with[with.IndexOf("# Test coverage", StringComparison.Ordinal)..with.IndexOf("# Repository map", StringComparison.Ordinal)];
        var sentences = section.Split('\n')[1].Split(". ", StringSplitOptions.RemoveEmptyEntries).Length;
        Assert.InRange(sentences, 1, 3);
        Assert.Contains("# Test coverage", SystemPromptBuilder.Build("/repo", null, "x"));   // the default describes everything
    }

    // ---- prompt sections follow the features ----

    [Fact]
    public void System_prompt_describes_only_the_features_that_are_present()
    {
        var full = SystemPromptBuilder.Build("/repo", null, "x");
        Assert.Contains("# Knowledge base", full);
        Assert.Contains("# OpenSpec (spec-driven changes)", full);
        Assert.Contains("openspec_archive", full);
        Assert.DoesNotContain("OpenSpec tools are not loaded", full);

        var bare = SystemPromptBuilder.Build("/repo", null, "x", new ToolFeatures(false, false, false));
        Assert.DoesNotContain("knowledge_search", bare);
        Assert.DoesNotContain("openspec_", bare);
        Assert.Contains("OpenSpec tools are not loaded", bare);
        Assert.Contains("# Repository map", bare);
        Assert.Contains("# Communication", bare);
        Assert.True(full.Length - bare.Length > 2_000, $"{full.Length} vs {bare.Length}");

        foreach (var prompt in new[] { full, bare, SystemPromptBuilder.Build("/repo", "memo", "x", new ToolFeatures(false, true, false)) })
        {
            Assert.DoesNotContain("<!--", prompt);
            Assert.DoesNotContain("{{", prompt);
            Assert.DoesNotContain("\n\n\n", prompt);
        }
    }

    [Fact]
    public void Mode_prompts_mention_openspec_tools_only_when_openspec_is_present()
    {
        var off = new ToolFeatures(true, true, false);
        Assert.Contains("openspec_validate", SystemPromptBuilder.PlanMode);
        Assert.Contains("openspec_archive", SystemPromptBuilder.ExecuteMode);
        Assert.DoesNotContain("openspec_", SystemPromptBuilder.PlanModeFor(off));
        Assert.DoesNotContain("openspec_", SystemPromptBuilder.ExecuteModeFor(off));
        Assert.Contains("plan_verify", SystemPromptBuilder.PlanModeFor(off));
        Assert.Contains("Commit only when the user asks.", SystemPromptBuilder.ExecuteModeFor(off));
        Assert.DoesNotContain("<!--", SystemPromptBuilder.PlanModeFor(off) + SystemPromptBuilder.ExecuteModeFor(off) + SystemPromptBuilder.PlanMode + SystemPromptBuilder.ExecuteMode);
    }

    [Fact]
    public void Harness_options_take_the_prompt_sections_from_the_tool_set()
    {
        using var dir = new TempDir();
        using var host = new ToolHost();
        var tools = new ToolFeatures(false, false, false).Select(host.Tools);
        var o = HarnessAgentFactory.BuildOptions(new AssSettings(), dir.Path, null, tools, null, toolFeatures: ToolFeatures.FromTools(tools));
        Assert.DoesNotContain("knowledge_search", o.HarnessInstructions);
        Assert.DoesNotContain("openspec_", o.AgentModeProviderOptions!.Modes![0].Instructions);
        Assert.DoesNotContain(o.ChatOptions!.Tools!, t => t.Name.StartsWith("ef_"));
    }

    [Fact]
    public void An_unknown_feature_name_in_a_prompt_is_a_programming_error()
    {
        Assert.Throws<InvalidOperationException>(() => SystemPromptBuilder.ApplyFeatures("<!-- if:NOPE -->\nx\n<!-- end:NOPE -->\n", ToolFeatures.All));
        Assert.Equal("a\nb\n", SystemPromptBuilder.ApplyFeatures("a\n<!-- if:EF -->\nef\n<!-- end:EF -->\n<!-- ifnot:EF -->\nb\n<!-- end:EF -->\n", new ToolFeatures(false, true, true)));
    }

    // ---- composition ----

    private sealed class Root(string path) : IWorkspaceRoot
    {
        public string RootPath => path;
        public Result<string> Resolve(string p) => p;
        public string ToRelative(string p) => p;
    }

    private sealed class CapturingHarness : IHarnessAgentFactory
    {
        public List<string> ToolNames { get; private set; } = [];
        public Task<HarnessAgentBundle> CreateAsync(IChatClient chatClient, AssSettings settings, IEnumerable<AITool> tools, CancellationToken ct)
        {
            var list = tools.ToList();
            ToolNames = list.Select(t => t.Name).ToList();
            var agent = Harness.BuildAgent(chatClient, Path.GetTempPath(), list, settings);
            return Task.FromResult(new HarnessAgentBundle(agent, HarnessAgentFactory.ComputeConfigHash(settings, list), Ass.Agent.Skills.ProjectSkillsStatus.NoProjectSkills));
        }
    }

    private static async Task<(List<string> Agent, List<string> Research, string Hash)> Compose(string root, AssSettings settings)
    {
        using var host = new ToolHost(s =>
        {
            s.AddSingleton<ISettingsProvider>(new FixedSettings(settings));
            s.AddSingleton<IWorkspaceRoot>(new Root(root));
            s.AddSingleton<ISkillTrustStore, NoTrust>();
            s.AddSingleton<IHarnessAgentFactory, CapturingHarness>();
            s.AddAgent(userSkillsDirectory: Path.Combine(root, "no-user-skills"));
        });
        var runtime = await host.Services.GetRequiredService<IAgentRunnerFactory>().CreateAsync(default);
        Assert.True(runtime.IsSuccess, runtime.Error?.ToString());
        var harness = (CapturingHarness)host.Services.GetRequiredService<IHarnessAgentFactory>();
        var research = SubAgent.SelectTools(host.Services.GetRequiredService<SubAgentHost>().Tools!, SubAgentProfile.Research.AllowedTools).Select(t => t.Name).ToList();
        return (harness.ToolNames, research, runtime.Value.Runner.ConfigHash);
    }

    private sealed class FixedSettings(AssSettings s) : ISettingsProvider
    {
        public Task<AssSettings> LoadAsync(CancellationToken ct) => Task.FromResult(s);
        public Task RememberGitInitDeclinedAsync(string rootPath, CancellationToken ct) => Task.CompletedTask;
        public Task SaveSettingAsync(string key, object? value, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NoTrust : ISkillTrustStore
    {
        public Task<bool> IsTrustedAsync(string key, CancellationToken ct) => Task.FromResult(false);
        public Task TrustAsync(string key, CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public async Task The_runner_factory_gives_the_agent_and_its_sub_agents_only_the_usable_groups()
    {
        using var dir = new TempDir();
        Write(dir.Path, "src/App/App.csproj", PlainProject);

        var (bare, bareResearch, bareHash) = await Compose(dir.Path, new AssSettings { Model = "m" });
        Assert.DoesNotContain(bare, n => n.StartsWith("ef_") || n.StartsWith("knowledge_") || n.StartsWith("openspec_") || n.StartsWith("coverage_"));
        Assert.Contains("read_file", bare);
        Assert.DoesNotContain("knowledge_search", bareResearch);
        Assert.Contains("grep", bareResearch);

        var (again, _, againHash) = await Compose(dir.Path, new AssSettings { Model = "m" });
        Assert.Equal(bare, again);
        Assert.Equal(bareHash, againHash);   // same workspace, same tools: saved sessions stay resumable

        Write(dir.Path, "src/Data/Data.csproj", EfProject);
        Write(dir.Path, "tests/App.Tests/App.Tests.csproj", CoverletProject);
        Directory.CreateDirectory(Path.Combine(dir.Path, "openspec"));
        var (full, fullResearch, fullHash) = await Compose(dir.Path, new AssSettings { Model = "m", KnowledgeBasePath = "/docs" });
        Assert.Equal(ToolNames.All.Order(), full.Order());
        Assert.Contains("knowledge_search", fullResearch);
        Assert.DoesNotContain(fullResearch, n => n.StartsWith("coverage_"));   // measuring is the main agent's job
        Assert.NotEqual(bareHash, fullHash);
    }
}
