using Ass.Application.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Infrastructure.Git.Tests;

public class MonorepoAndStateTests
{
    private sealed class Mono : IDisposable
    {
        public string Top { get; } = Path.Combine(Path.GetTempPath(), "ass-mono-" + Guid.NewGuid().ToString("N"));
        public string Work => Path.Combine(Top, "src", "App");
        public ServiceProvider Services { get; }
        public Mono()
        {
            Directory.CreateDirectory(Work);
            Services = new ServiceCollection().AddGitInfrastructure(Work).BuildServiceProvider();
        }
        public ICheckpointService Checkpoints => Services.GetRequiredService<ICheckpointService>();
        public IGitService Git => Services.GetRequiredService<IGitService>();
        public void Write(string rel, string text)
        {
            var p = Path.Combine(Top, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, text);
        }
        public string Read(string rel) => File.ReadAllText(Path.Combine(Top, rel));
        public string Run(string cwd, params string[] args)
        {
            var psi = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            psi.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
            using var p = System.Diagnostics.Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd(); p.WaitForExit();
            return o;
        }
        public void Dispose() { Services.Dispose(); try { Directory.Delete(Top, true); } catch { } }
    }

    [Fact]
    public async Task Undo_works_when_the_solution_is_a_subdirectory_of_a_larger_repo()
    {
        using var m = new Mono();
        m.Run(m.Top, "init", "-q");
        m.Run(m.Top, "config", "user.name", "T"); m.Run(m.Top, "config", "user.email", "t@e.x");
        m.Write("README.md", "top");
        m.Write("src/App/a.cs", "a1");
        m.Write("src/App/gone.cs", "keep me");
        m.Run(m.Top, "add", "-A"); m.Run(m.Top, "commit", "-q", "-m", "init");

        var cp = (await m.Checkpoints.CreateAsync("turn", default)).Value;
        File.WriteAllText(Path.Combine(m.Work, "a.cs"), "changed");
        File.Delete(Path.Combine(m.Work, "gone.cs"));
        File.WriteAllText(Path.Combine(m.Work, "new.cs"), "new");

        var res = await m.Checkpoints.RestoreAsync(cp.Id, default);

        Assert.True(res.IsSuccess, res.Error?.ToString());
        Assert.Empty(res.Value.Errors);
        Assert.Equal("a1", m.Read("src/App/a.cs"));
        Assert.Equal("keep me", m.Read("src/App/gone.cs"));
        Assert.False(File.Exists(Path.Combine(m.Work, "new.cs")));
    }

    [Fact]
    public async Task Agent_state_is_not_committed_and_not_checkpointed()
    {
        using var r = new TestRepo();
        r.InitWithUser();
        r.Write("a.cs", "a");
        r.Write(".ass/skills/s/SKILL.md", "---\nname: s\ndescription: d\n---\nx");
        r.Write(".ass/sessions/1.json", "{\"secret\":\"sk-live\"}");
        r.Write(".ass/memory/m.md", "memory");

        var c = await r.Git.CommitAsync("c", null, default);
        Assert.True(c.IsSuccess, c.Error?.ToString());
        var tracked = r.Run("ls-files");
        Assert.Contains("a.cs", tracked);
        Assert.Contains(".ass/skills/s/SKILL.md", tracked);
        Assert.DoesNotContain(".ass/sessions", tracked);
        Assert.DoesNotContain(".ass/memory", tracked);

        r.Write(".ass/sessions/2.json", "{}");
        var cp = (await r.Checkpoints.CreateAsync("t", default)).Value;
        var files = r.Run("ls-tree", "-r", "--name-only", "refs/ass/checkpoints/" + cp.Id);
        Assert.DoesNotContain(".ass/sessions", files);
    }
}
