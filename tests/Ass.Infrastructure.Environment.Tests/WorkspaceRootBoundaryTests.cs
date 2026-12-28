using Ass.Application.Models;

namespace Ass.Infrastructure.Environment.Tests;

public class WorkspaceRootBoundaryTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Root_path_is_required(string root) => Assert.Throws<ArgumentException>(() => new WorkspaceRoot(root));

    [Fact]
    public void Root_that_cannot_be_resolved_is_rejected()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        File.CreateSymbolicLink(Path.Combine(d.Path, "loop-a"), Path.Combine(d.Path, "loop-b"));
        File.CreateSymbolicLink(Path.Combine(d.Path, "loop-b"), Path.Combine(d.Path, "loop-a"));
        var ex = Assert.Throws<ArgumentException>(() => new WorkspaceRoot(Path.Combine(d.Path, "loop-a")));
        Assert.Contains("Cannot resolve workspace root", ex.Message);
    }

    [Fact]
    public void Symlinked_root_is_canonicalised_and_confines_to_the_real_directory()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        var real = new WorkspaceRoot(d.Root).RootPath;
        var alias = Path.Combine(d.Path, "alias");
        Directory.CreateSymbolicLink(alias, d.Root);
        File.WriteAllText(Path.Combine(d.Outside, "secret"), "x");

        var ws = new WorkspaceRoot(alias);
        Assert.Equal(real, ws.RootPath);
        // paths given through the alias and through the real directory are the same place
        Assert.Equal(Path.Combine(real, "a.txt"), ws.Resolve(Path.Combine(alias, "a.txt")).Value);
        Assert.Equal(Path.Combine(real, "a.txt"), ws.Resolve(Path.Combine(real, "a.txt")).Value);
        // '..' from the alias is applied to the real directory, not to the alias' parent
        Assert.Equal("path.outside_root", ws.Resolve(Path.Combine(alias, "..", "outside", "secret")).Error?.Code);
        Assert.Equal("path.outside_root", ws.Resolve("../outside/secret").Error?.Code);
    }

    [Fact]
    public void Root_given_relative_or_with_a_trailing_separator_is_the_same_root()
    {
        using var d = new TestDir();
        var plain = new WorkspaceRoot(d.Root);
        Assert.Equal(plain.RootPath, new WorkspaceRoot(d.Root + Path.DirectorySeparatorChar).RootPath);
        Assert.Equal(plain.RootPath, new WorkspaceRoot(Path.Combine(d.Root, "sub", "..")).RootPath);
    }

    [Fact]
    public void More_dotdots_than_there_are_directories_end_at_the_filesystem_root_and_stay_outside()
    {
        using var d = new TestDir();
        var ws = d.Workspace();
        var up = string.Join('/', Enumerable.Repeat("..", 64));
        Assert.Equal("path.outside_root", ws.Resolve(up).Error?.Code);
        Assert.Equal("path.outside_root", ws.Resolve(up + "/etc/passwd").Error?.Code);
        // ... and walking all the way up and back down into the root is the root again
        var back = up + ws.RootPath.Replace('\\', '/')[Path.GetPathRoot(ws.RootPath)!.Length..].Insert(0, "/") + "/x.txt";
        Assert.Equal(Path.Combine(ws.RootPath, "x.txt"), ws.Resolve(back).Value);
    }

    [Fact]
    public void Root_dot_and_absolute_paths_inside_resolve_to_the_root()
    {
        using var d = new TestDir();
        var ws = d.Workspace();
        Assert.Equal(ws.RootPath, ws.Resolve(".").Value);
        Assert.Equal(ws.RootPath, ws.Resolve(ws.RootPath).Value);
        Assert.Equal(ws.RootPath, ws.Resolve("a/..").Value);
        Assert.Equal(ws.RootPath, ws.Resolve("./a/./../").Value);
        Assert.Equal(Path.Combine(ws.RootPath, "a", "b.txt"), ws.Resolve("a//b.txt").Value);
        Assert.Equal(Path.Combine(ws.RootPath, "a", "b.txt"), ws.Resolve(Path.Combine(ws.RootPath, "a", "b.txt")).Value);
        Assert.Equal(".", ws.ToRelative(ws.RootPath));
        Assert.Equal("a/b.txt", ws.ToRelative(Path.Combine(ws.RootPath, "a", "b.txt")));
    }

    [Fact]
    public void Is_inside_accepts_the_root_and_its_descendants_only()
    {
        using var d = new TestDir();
        var ws = d.Workspace();
        Assert.True(ws.IsInside(ws.RootPath));
        Assert.True(ws.IsInside(Path.Combine(ws.RootPath, "a", "b")));
        Assert.False(ws.IsInside(ws.RootPath + "x"));
        Assert.False(ws.IsInside(Path.GetDirectoryName(ws.RootPath)!));
        Assert.False(ws.IsInside(Path.Combine(d.Path, "outside")));
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) Assert.False(ws.IsInside(ws.RootPath.ToUpperInvariant()));
    }

    [Fact]
    public void Filesystem_root_as_workspace_contains_every_absolute_path()
    {
        if (OperatingSystem.IsWindows()) return;
        var ws = new WorkspaceRoot("/");
        Assert.Equal("/", ws.RootPath);
        Assert.True(ws.IsInside("/"));
        Assert.True(ws.IsInside("/ass-no-such-dir/x"));
        Assert.Equal("/ass-no-such-dir/x", ws.Resolve("ass-no-such-dir/x").Value);
        Assert.Equal("/", ws.Resolve("../..").Value);
        Assert.Equal("ass-no-such-dir/x", ws.ToRelative("/ass-no-such-dir/x"));
    }

    [Fact]
    public void Absolute_and_chained_links_are_followed_to_where_they_really_end()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        var ws = d.Workspace();
        Directory.CreateDirectory(d.InRoot("real/deep"));
        File.WriteAllText(Path.Combine(d.Outside, "secret"), "x");

        Directory.CreateSymbolicLink(d.InRoot("abs-in"), d.InRoot("real"));                   // absolute target inside
        Directory.CreateSymbolicLink(d.InRoot("hop1"), "hop2");                               // relative chain ending inside
        Directory.CreateSymbolicLink(d.InRoot("hop2"), "abs-in/deep");
        Directory.CreateSymbolicLink(d.InRoot("out1"), "out2");                               // relative chain ending outside
        Directory.CreateSymbolicLink(d.InRoot("out2"), d.Outside);
        Directory.CreateSymbolicLink(d.InRoot("real/up"), "../..");                           // link to the root's parent

        Assert.Equal(Path.Combine(ws.RootPath, "real", "f"), ws.Resolve("abs-in/f").Value);
        Assert.Equal(Path.Combine(ws.RootPath, "real", "deep", "f"), ws.Resolve("hop1/f").Value);
        Assert.Equal("path.outside_root", ws.Resolve("out1/secret").Error?.Code);
        Assert.Equal("path.outside_root", ws.Resolve("out1/new/file").Error?.Code);
        Assert.Equal("path.outside_root", ws.Resolve("real/up/outside/secret").Error?.Code);
        // leaving through a link and coming back in by name is inside again
        Assert.Equal(Path.Combine(ws.RootPath, "real"), ws.Resolve("real/up/root/real").Value);
    }

    [Fact]
    public void A_link_to_itself_fails_as_invalid_for_reads_and_writes()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        File.CreateSymbolicLink(d.InRoot("self"), "self");
        var ws = d.Workspace();
        var read = ws.Resolve("self/x");
        Assert.Equal("path.invalid", read.Error?.Code);
        Assert.Equal("Too many symbolic links.", read.Error?.Message);
        Assert.Equal("path.invalid", ws.ResolveForWrite("self").Error?.Code);
    }

    [Fact]
    public void Write_resolution_passes_resolve_failures_through()
    {
        using var d = new TestDir();
        var ws = d.Workspace();
        Assert.Equal("path.outside_root", ws.ResolveForWrite("../outside/x").Error?.Code);
        Assert.Equal("path.invalid", ws.ResolveForWrite(" ").Error?.Code);
        Assert.Equal("path.invalid", ws.ResolveForWrite("a\0b").Error?.Code);
        Assert.Equal(Path.Combine(ws.RootPath, "src", "a.cs"), ws.ResolveForWrite("src/a.cs").Value);
        Assert.Equal(ws.RootPath, ws.ResolveForWrite(".").Value);
    }

    [Theory]
    [InlineData(".git")]
    [InlineData(".ass")]
    [InlineData("./.git/config")]
    [InlineData("a/../.git/config")]
    [InlineData(".git./config")]
    [InlineData(".git /config")]
    [InlineData(".ass. ./state.json")]
    [InlineData("deep/er/.ass/x")]
    [InlineData("sub/.git")]
    public void Protected_names_are_denied_in_every_spelling_that_reaches_them(string p)
    {
        using var d = new TestDir();
        var r = d.Workspace().ResolveForWrite(p);
        Assert.Equal("path.protected", r.Error?.Code);
    }

    [Theory]
    [InlineData(".gitignore")]
    [InlineData(".github/workflows/ci.yml")]
    [InlineData(".gitattributes")]
    [InlineData("src/.assets/x")]
    [InlineData("x.git/config")]
    [InlineData("git/config")]
    public void Names_that_only_resemble_protected_ones_are_writable(string p)
    {
        using var d = new TestDir();
        Assert.True(d.Workspace().ResolveForWrite(p).IsSuccess);
    }

    [Fact]
    public void Links_into_protected_directories_are_denied_for_writing_under_any_name()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        Directory.CreateDirectory(d.InRoot(".git/hooks"));
        Directory.CreateDirectory(d.InRoot(".ass/plans"));
        Directory.CreateDirectory(d.InRoot(".ass/memory"));
        Directory.CreateSymbolicLink(d.InRoot("innocent"), d.InRoot(".git"));
        Directory.CreateSymbolicLink(d.InRoot("hooks"), ".git/hooks");
        File.CreateSymbolicLink(d.InRoot("notes.md"), ".ass/memory/project.md");
        Directory.CreateSymbolicLink(d.InRoot(".ass/plans/escape"), "../memory");
        Directory.CreateSymbolicLink(d.InRoot(".ass/plans/out"), d.Outside);
        var ws = d.Workspace();

        Assert.Equal("path.protected", ws.ResolveForWrite("innocent/config").Error?.Code);
        Assert.Equal("path.protected", ws.ResolveForWrite("hooks/pre-commit").Error?.Code);
        Assert.Equal("path.protected", ws.ResolveForWrite("notes.md").Error?.Code);
        // the writable plans folder cannot be used as a way into the rest of .ass, or out of the workspace
        Assert.Equal("path.protected", ws.ResolveForWrite(".ass/plans/escape/project.md").Error?.Code);
        Assert.Equal("path.outside_root", ws.ResolveForWrite(".ass/plans/out/x.md").Error?.Code);
        // reading through the same links is allowed
        Assert.Equal(Path.Combine(ws.RootPath, ".git", "config"), ws.Resolve("innocent/config").Value);
    }

    [Fact]
    public void A_link_into_the_plans_folder_is_writable_like_the_folder_itself()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        Directory.CreateDirectory(d.InRoot(".ass/plans"));
        Directory.CreateSymbolicLink(d.InRoot("plans"), ".ass/plans");
        var ws = d.Workspace();
        Assert.Equal(Path.Combine(ws.RootPath, ".ass", "plans", "p.md"), ws.ResolveForWrite("plans/p.md").Value);
        Assert.Equal("path.protected", ws.ResolveForWrite(".ass/plans/.ass/x").Error?.Code);
    }
}

public class ShellRunnerBoundaryTests
{
    private static ShellRunner Runner(TestDir d) => new(d.Workspace());

    [Theory]
    [InlineData("")]
    [InlineData("  \n ")]
    public async Task Empty_command_is_rejected_without_starting_anything(string command)
    {
        using var d = new TestDir();
        var r = await Runner(d).RunAsync(new ShellRequest(command), default);
        Assert.Equal("shell.invalid", r.Error?.Code);
    }

    [Fact]
    public async Task Working_directory_must_be_a_directory_inside_the_workspace()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        d.Write("file.txt", "x");
        Directory.CreateSymbolicLink(d.InRoot("out"), d.Outside);
        var runner = Runner(d);

        Assert.Equal("shell.invalid_cwd", (await runner.RunAsync(new ShellRequest("pwd", "file.txt"), default)).Error?.Code);
        Assert.Equal("path.outside_root", (await runner.RunAsync(new ShellRequest("pwd", "out"), default)).Error?.Code);
        Assert.Equal("path.outside_root", (await runner.RunAsync(new ShellRequest("pwd", d.Outside), default)).Error?.Code);
        Assert.Equal("path.invalid", (await runner.RunAsync(new ShellRequest("pwd", "a\0b"), default)).Error?.Code);
        // blank means the root, an absolute path inside is accepted
        Assert.Equal(d.Workspace().RootPath, (await runner.RunAsync(new ShellRequest("pwd", "  "), default)).Value.Output.Trim());
        Directory.CreateDirectory(d.InRoot("sub"));
        Assert.Equal(Path.Combine(d.Workspace().RootPath, "sub"), (await runner.RunAsync(new ShellRequest("pwd", d.InRoot("sub")), default)).Value.Output.Trim());
    }

    [Fact]
    public async Task Non_positive_timeout_falls_back_to_the_default_instead_of_killing_at_once()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        foreach (var timeout in new TimeSpan?[] { TimeSpan.Zero, TimeSpan.FromSeconds(-5), null })
        {
            var r = await Runner(d).RunAsync(new ShellRequest("echo ok", Timeout: timeout), default);
            Assert.False(r.Value.TimedOut);
            Assert.Equal(0, r.Value.ExitCode);
            Assert.Equal("ok", r.Value.Output.Trim());
        }
    }

    [Fact]
    public async Task Timed_out_command_reports_minus_one_whatever_the_shell_would_have_returned()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        var r = await Runner(d).RunAsync(new ShellRequest("trap 'exit 7' TERM; echo begin; sleep 30", Timeout: TimeSpan.FromMilliseconds(600)), default);
        Assert.True(r.Value.TimedOut);
        Assert.Equal(-1, r.Value.ExitCode);
        Assert.Contains("begin", r.Value.Output);
    }

    [Fact]
    public async Task Output_cap_has_a_floor_and_never_splits_a_multibyte_character()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        // 'é' is two bytes in UTF-8; an odd budget must stop before half a character. A cap below 1024 is raised to 1024.
        var r = await Runner(d).RunAsync(new ShellRequest("printf 'a'; for i in $(seq 1 3000); do printf 'é'; done", MaxOutputBytes: 10), default);
        Assert.True(r.Value.OutputTruncated);
        Assert.Equal(0, r.Value.ExitCode);
        Assert.StartsWith("aé", r.Value.Output);
        // The beginning and the end are kept, with a line between them that says how much is missing.
        var parts = System.Text.RegularExpressions.Regex.Match(r.Value.Output, @"^a(é+)\n\[\.\.\. (\d+) bytes of output omitted \.\.\.\]\n(é+)$");
        Assert.True(parts.Success);
        var kept = 1 + 2 * (parts.Groups[1].Length + parts.Groups[3].Length);
        Assert.InRange(kept, 1021, 1024);
        Assert.Equal(6001, kept + int.Parse(parts.Groups[2].Value));

        var small = await Runner(d).RunAsync(new ShellRequest("printf 'short'", MaxOutputBytes: 10), default);
        Assert.False(small.Value.OutputTruncated);
        Assert.Equal("short", small.Value.Output);
    }

    [Fact]
    public async Task Cancellation_before_the_command_finishes_throws_instead_of_returning_a_result()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Runner(d).RunAsync(new ShellRequest("sleep 30"), cts.Token));
    }

    [Theory]
    [InlineData("ass", true)]
    [InlineData("Ass_Model", true)]
    [InlineData("my_token", true)]
    [InlineData("DB_PASSWORD", true)]
    [InlineData("DB_PASSWD", true)]
    [InlineData("OPENAI_APIKEY", true)]
    [InlineData("CLIENT_SECRET", true)]
    [InlineData("AWS_ACCESS_KEY", true)]
    [InlineData("SSH_PRIVATE_KEY", true)]
    [InlineData("DB_CONNECTION_STRING", true)]
    [InlineData("ASSEMBLY", false)]
    [InlineData("TOKEN_COUNT", false)]
    [InlineData("TOKEN", false)]
    [InlineData("LANG", false)]
    public void Secret_variable_names_are_recognised_by_prefix_and_suffix_in_any_case(string name, bool secret) =>
        Assert.Equal(secret, ShellRunner.IsSecretVariable(name));

    [Fact]
    public async Task Ordinary_variables_reach_the_command_and_secret_ones_do_not()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        System.Environment.SetEnvironmentVariable("ZZ_ASSTEST_PLAIN", "visible-value");
        System.Environment.SetEnvironmentVariable("ZZ_ASSTEST_PASSWORD", "hidden-value");
        try
        {
            var r = await Runner(d).RunAsync(new ShellRequest("echo \"[$ZZ_ASSTEST_PLAIN][$ZZ_ASSTEST_PASSWORD]\""), default);
            Assert.Equal("[visible-value][]", r.Value.Output.Trim());
        }
        finally
        {
            System.Environment.SetEnvironmentVariable("ZZ_ASSTEST_PLAIN", null);
            System.Environment.SetEnvironmentVariable("ZZ_ASSTEST_PASSWORD", null);
        }
    }
}
