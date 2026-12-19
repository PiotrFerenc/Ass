using Ass.Agent.Prompt;
using Ass.Agent.Runtime;
using Ass.Application.Models;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

public class OptionsAndPromptTests
{
    [Fact]
    public void Settings_map_to_harness_options()
    {
        using var dir = new TempDir();
        var settings = new AssSettings { Provider = "x", Model = "m", MaxContextWindowTokens = 123_000, MaxOutputTokens = 4_000, MaximumIterationsPerRequest = 7 };
        var tool = Harness.ReadTool();

        var o = HarnessAgentFactory.BuildOptions(settings, dir.Path, "Use tabs.", [tool], null);

        Assert.Equal(123_000, o.MaxContextWindowTokens);
        Assert.Equal(4_000, o.MaxOutputTokens);
        Assert.Equal(7, o.MaximumIterationsPerRequest);
        Assert.True(o.DisableWebSearch);
        Assert.False(o.DisableTodoProvider);
        Assert.False(o.DisableAgentModeProvider);
        Assert.False(o.DisableFileMemory);
        Assert.False(o.DisableOpenTelemetry);
        Assert.Equal("plan", o.AgentModeProviderOptions!.DefaultMode);
        Assert.Null(o.BackgroundAgents);
        Assert.Null(o.LoopEvaluators);
        Assert.Null(o.FileAccessStore);
        Assert.Same(tool, Assert.Single(o.ChatOptions!.Tools!));
        Assert.Contains("Use tabs.", o.HarnessInstructions);
        Assert.Contains(dir.Path, o.HarnessInstructions);
    }

    [Fact]
    public void Without_skills_source_skills_provider_is_disabled_to_avoid_cwd_discovery()
    {
        using var dir = new TempDir();
        var o = HarnessAgentFactory.BuildOptions(new AssSettings(), dir.Path, null, [], null);
        Assert.True(o.DisableAgentSkillsProvider);
        Assert.Null(o.AgentSkillsSource);
    }

    [Fact]
    public void File_memory_is_created_inside_workspace()
    {
        using var dir = new TempDir();
        HarnessAgentFactory.BuildOptions(new AssSettings(), dir.Path, null, [], null);
        Assert.True(Directory.Exists(Path.Combine(dir.Path, ".ass", "memory")));
    }

    [Fact]
    public void Each_mode_has_its_own_prompt_and_the_system_prompt_is_mode_neutral()
    {
        var o = HarnessAgentFactory.BuildOptions(new Ass.Application.Models.AssSettings(), Path.GetTempPath(), null, [], null).AgentModeProviderOptions!;
        Assert.Equal(["plan", "execute"], o.Modes!.Select(m => m.Name));
        var plan = o.Modes![0].Instructions;
        var exec = o.Modes![1].Instructions;
        Assert.Contains("Nothing in the workspace changes", plan);
        Assert.Contains("openspec_validate", plan);
        Assert.DoesNotContain("Work loop", plan);
        Assert.Contains("Work loop", exec);
        Assert.Contains("build_project", exec);
        Assert.DoesNotContain("What you must not do", exec);
        var system = SystemPromptBuilder.Build("/repo", null, "x");
        Assert.DoesNotContain("Work loop", system);
        Assert.DoesNotContain("What you must not do", system);
    }

    [Fact]
    public void Prompt_contains_environment_guidance_and_memory_only_when_present()
    {
        var p = SystemPromptBuilder.Build("/repo", "Always run tests.", "TestOS");
        Assert.Contains("/repo", p);
        Assert.Contains("TestOS", p);
        Assert.Contains("Roslyn", p);
        Assert.Contains("preview", p, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Always run tests.", p);
        Assert.DoesNotContain("{{", p);
        Assert.DoesNotContain("Project memory", SystemPromptBuilder.Build("/repo", null, "x"));
    }

    [Fact]
    public void Config_hash_depends_on_provider_model_and_tools_but_not_api_key()
    {
        var t1 = Harness.ReadTool();
        var a = HarnessAgentFactory.ComputeConfigHash(new AssSettings { Provider = "A", Model = "m", ApiKey = "k1" }, [t1]);
        Assert.Equal(a, HarnessAgentFactory.ComputeConfigHash(new AssSettings { Provider = "a", Model = "m", ApiKey = "k2" }, [t1]));
        Assert.NotEqual(a, HarnessAgentFactory.ComputeConfigHash(new AssSettings { Provider = "a", Model = "m2" }, [t1]));
        Assert.NotEqual(a, HarnessAgentFactory.ComputeConfigHash(new AssSettings { Provider = "a", Model = "m" }, []));
    }

    [Fact]
    public void Config_hash_changes_with_content_of_any_prompt()
    {
        var t = new[] { Harness.ReadTool() };
        var st = new AssSettings { Provider = "a", Model = "m" };
        string H(string a, string b, string c) => HarnessAgentFactory.ComputeConfigHash(st, t, SystemPromptBuilder.Fingerprint(a, b, c));
        var h = H("sys", "plan", "exec");
        Assert.Equal(h, H("sys", "plan", "exec"));
        Assert.NotEqual(h, H("sys2", "plan", "exec"));
        Assert.NotEqual(h, H("sys", "plan2", "exec"));
        Assert.NotEqual(h, H("sys", "plan", "exec2"));
        Assert.NotEqual(H("ab", "c", "d"), H("a", "bc", "d"));
        Assert.Equal(HarnessAgentFactory.ComputeConfigHash(st, t), HarnessAgentFactory.ComputeConfigHash(st, t));
    }
}
