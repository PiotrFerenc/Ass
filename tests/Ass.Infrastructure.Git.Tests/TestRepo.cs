using System.Diagnostics;
using Ass.Application.Abstractions;
using Ass.Infrastructure.Git;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Infrastructure.Git.Tests;

internal sealed class TestRepo : IDisposable
{
    public string Root { get; }
    public ServiceProvider Services { get; }
    public IGitService Git => Services.GetRequiredService<IGitService>();
    public ICheckpointService Checkpoints => Services.GetRequiredService<ICheckpointService>();

    /// <param name="root">Where the repository lives (default: a new temporary directory). The caller cleans up anything it creates outside it.</param>
    public TestRepo(Action<GitOptions>? configure = null, string? root = null)
    {
        Root = root ?? Path.Combine(Path.GetTempPath(), "ass-git-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        Services = NewServices(configure);
    }

    /// <summary>A second, independent set of services over the same repository (what a new process would see).</summary>
    public ServiceProvider NewServices(Action<GitOptions>? configure = null) =>
        new ServiceCollection().AddGitInfrastructure(o => { o.WorkingDirectory = Root; configure?.Invoke(o); }).BuildServiceProvider();

    /// <summary>Initialises a repo with a local identity (for tests that need a user-made commit).</summary>
    public void InitWithUser()
    {
        Run("init", "-q");
        Run("config", "user.name", "Tester");
        Run("config", "user.email", "t@example.com");
        Run("config", "commit.gpgsign", "false");
    }

    public string Path_(string rel) => Path.Combine(Root, rel.Replace('/', Path.DirectorySeparatorChar));
    public void Write(string rel, string text)
    {
        var p = Path_(rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
    }
    public void WriteBytes(string rel, byte[] b)
    {
        var p = Path_(rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, b);
    }
    public string Read(string rel) => File.ReadAllText(Path_(rel));
    public bool Exists(string rel) => File.Exists(Path_(rel));

    public string Run(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = Root, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        var e = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {e}");
        return o;
    }

    public void Dispose()
    {
        Services.Dispose();
        try
        {
            foreach (var f in Directory.EnumerateFileSystemEntries(Root, "*", SearchOption.AllDirectories))
                try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            Directory.Delete(Root, true);
        }
        catch { }
    }
}
