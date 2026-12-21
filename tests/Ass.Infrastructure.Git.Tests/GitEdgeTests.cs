using Ass.Infrastructure.Git;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Infrastructure.Git.Tests;

public class SecretScannerTests
{
    [Theory]
    [InlineData(".env", true)]
    [InlineData(".ENV", true)]
    [InlineData("deploy/.env", true)]
    [InlineData(".env.local", true)]
    [InlineData(".env.production", true)]
    [InlineData(".env.example.local", true)]
    [InlineData(".env.example", false)]
    [InlineData(".env.SAMPLE", false)]
    [InlineData(".env.template", false)]
    [InlineData(".env.dist", false)]
    [InlineData(".envrc", false)]
    [InlineData("id_rsa", true)]
    [InlineData("home/.ssh/ID_ED25519", true)]
    [InlineData("id_rsa.pub", false)]
    [InlineData(".netrc", true)]
    [InlineData(".npmrc", true)]
    [InlineData(".pgpass", true)]
    [InlineData(".git-credentials", true)]
    [InlineData("cfg/credentials.json", true)]
    [InlineData("Secrets.JSON", true)]
    [InlineData("service-account.json", true)]
    [InlineData("infra/terraform.tfvars", true)]
    [InlineData("server.pem", true)]
    [InlineData("server.KEY", true)]
    [InlineData("cert.pfx", true)]
    [InlineData("cert.p12", true)]
    [InlineData("store.jks", true)]
    [InlineData("release.keystore", true)]
    [InlineData("putty.ppk", true)]
    [InlineData("keys.txt", false)]
    [InlineData("pem", false)]
    [InlineData("public.crt", false)]
    [InlineData("appsettings.json", false)]
    [InlineData("src/Program.cs", false)]
    public void Secret_file_names(string path, bool secret) => Assert.Equal(secret, SecretScanner.IsSecretByName(path));

    [Theory]
    [InlineData("config.json", "{ \"password\": \"hunter2hunter2\" }", true)]
    [InlineData("config.yml", "api_key: abcdef123456\n", true)]
    [InlineData("config.yaml", "API-KEY = 'abcdef123456'\n", true)]
    [InlineData("app.config", "<add key=\"x\" value=\"Server=db;Password=Sup3rS3cret;\" />", true)]
    [InlineData("settings.ini", "client_secret=abcdefghij\n", true)]
    [InlineData("gradle.properties", "auth-token: abcdefghij\n", true)]
    [InlineData("x.toml", "access_key = \"AKIAABCDEFGHIJKLMNOP\"\n", true)]
    [InlineData("prod.env", "PWD=abcdefgh\n", true)]
    [InlineData("notes.txt", "token: abcdef\n", true)]
    [InlineData("key.cfg", "-----BEGIN OPENSSH PRIVATE KEY-----\nabc\n", true)]
    [InlineData("key.xml", "<k>-----BEGIN PRIVATE KEY-----</k>", true)]
    [InlineData("a.json", "{ \"password\": \"short\" }", false)]                  // too short to be a real secret
    [InlineData("a.json", "{ \"password\": null, \"secret\": true, \"token\": false }", false)]
    [InlineData("a.yml", "password: ${DB_PASSWORD}\ntoken: <your-token-here>\nsecret: %SECRET%\n", false)]
    [InlineData("a.json", "{ \"tokenizer\": \"whitespace-based\", \"passwords\": 3 }", false)]
    [InlineData("a.txt", "-----BEGIN CERTIFICATE-----\nabc\n-----BEGIN PUBLIC KEY-----\n", false)]
    [InlineData("a.txt", "", false)]
    [InlineData("Program.cs", "var password = \"hunter2hunter2\";", false)]       // source files are not scanned
    [InlineData("README.md", "password: hunter2hunter2", false)]
    [InlineData("noextension", "password: hunter2hunter2", false)]
    public void Secret_file_content(string name, string content, bool secret)
    {
        using var r = new TestRepo();
        r.Write(name, content);
        Assert.Equal(secret, SecretScanner.IsSecretByContent(r.Path_(name)));
    }

    [Fact]
    public void Content_scan_skips_missing_binary_oversized_and_linked_files()
    {
        using var r = new TestRepo();
        const string secret = "password: hunter2hunter2\n";
        Assert.False(SecretScanner.IsSecretByContent(r.Path_("missing.json")));

        r.WriteBytes("binary.json", [.. System.Text.Encoding.UTF8.GetBytes(secret), 0]);
        Assert.False(SecretScanner.IsSecretByContent(r.Path_("binary.json")));

        r.Write("at-limit.txt", secret + new string('x', 256 * 1024 - secret.Length));
        r.Write("over-limit.txt", secret + new string('x', 256 * 1024 - secret.Length + 1));
        Assert.True(SecretScanner.IsSecretByContent(r.Path_("at-limit.txt")));
        Assert.False(SecretScanner.IsSecretByContent(r.Path_("over-limit.txt")));

        Directory.CreateDirectory(r.Path_("dir.json"));
        Assert.False(SecretScanner.IsSecretByContent(r.Path_("dir.json")));

        if (OperatingSystem.IsWindows()) return;
        r.Write("real.json", secret);
        File.CreateSymbolicLink(r.Path_("link.json"), "real.json");
        Assert.True(SecretScanner.IsSecretByContent(r.Path_("real.json")));
        Assert.False(SecretScanner.IsSecretByContent(r.Path_("link.json")));      // a link is committed as a link, not as its target's content

        if (Environment.UserName == "root") return;
        File.SetUnixFileMode(r.Path_("real.json"), UnixFileMode.None);
        try { Assert.False(SecretScanner.IsSecretByContent(r.Path_("real.json"))); }
        finally { File.SetUnixFileMode(r.Path_("real.json"), UnixFileMode.UserRead | UnixFileMode.UserWrite); }
    }
}

public class StatusParserTests
{
    [Fact]
    public void Parses_every_entry_kind_with_paths_that_contain_spaces()
    {
        var output = string.Join('\0',
            "# branch.oid 1234567890abcdef",
            "# branch.head feature/x y",
            "# branch.upstream origin/feature",
            "# branch.ab +1 -0",
            "1 .M N... 100644 100644 100644 aaaa bbbb plain file.txt",
            "1 A. N... 000000 100644 100644 0000 cccc added.txt",
            "2 R. N... 100644 100644 100644 aaaa aaaa R100 new name.txt", "old name.txt",
            "2 CM N... 100644 100644 100644 aaaa bbbb C75 copy of it.txt", "1 source that looks like an entry",
            "u UU N... 100644 100644 100644 100644 aaaa bbbb cccc both changed.txt",
            "u DU N... 100644 100644 000000 100644 aaaa bbbb cccc deleted by us.txt",
            "? un tracked.txt",
            "! ignored.log",
            "") + "\0";
        var s = StatusParser.Parse(output);
        Assert.Equal("feature/x y", s.Branch);
        Assert.Equal(
        [
            ("plain file.txt", " M"), ("added.txt", "A "), ("new name.txt", "R "), ("copy of it.txt", "CM"),
            ("both changed.txt", "UU"), ("deleted by us.txt", "DU"), ("un tracked.txt", "??"),
        ], s.Entries.Select(e => (e.Path, e.Status)));
    }

    [Fact]
    public void Detached_head_has_no_branch_and_truncated_or_unknown_records_are_ignored()
    {
        var s = StatusParser.Parse("# branch.head (detached)\0" + "1 .M N... 100644\0" + "2 R. too short\0orig\0" + "u UU short\0" + "?\0" + "1\0" + "x unknown record\0" + "? ok.txt\0");
        Assert.Null(s.Branch);
        Assert.Equal([("ok.txt", "??")], s.Entries.Select(e => (e.Path, e.Status)));

        var empty = StatusParser.Parse("");
        Assert.Null(empty.Branch);
        Assert.Empty(empty.Entries);
    }
}

public class GitServiceEdgeTests
{
    private static bool Root => Environment.UserName == "root";

    [Fact]
    public async Task Status_reports_merge_conflicts_and_a_detached_head_of_a_real_repository()
    {
        using var r = new TestRepo();
        r.InitWithUser();
        r.Write("f.txt", "base\n");
        r.Run("add", "-A"); r.Run("commit", "-q", "-m", "base");
        var main = r.Run("rev-parse", "--abbrev-ref", "HEAD").Trim();
        r.Run("switch", "-q", "-c", "other");
        r.Write("f.txt", "theirs\n");
        r.Run("commit", "-q", "-am", "theirs");
        r.Run("switch", "-q", main);
        r.Write("f.txt", "ours\n");
        r.Run("commit", "-q", "-am", "ours");
        Assert.Throws<InvalidOperationException>(() => r.Run("merge", "other"));       // conflict

        var conflicted = (await r.Git.StatusAsync(default)).Value;
        Assert.Equal(main, conflicted.Branch);
        Assert.Equal([("f.txt", "UU")], conflicted.Entries.Select(e => (e.Path, e.Status)));

        r.Run("merge", "--abort");
        r.Run("checkout", "-q", "--detach");
        var detached = (await r.Git.StatusAsync(default)).Value;
        Assert.Null(detached.Branch);
        Assert.Empty(detached.Entries);
    }

    [Fact]
    public async Task Operations_outside_a_repository_fail_with_codes_instead_of_throwing()
    {
        using var r = new TestRepo();
        r.Write("a.txt", "a");
        Assert.Equal("git.status_failed", (await r.Git.StatusAsync(default)).Error?.Code);
        Assert.Equal("git.diff_failed", (await r.Git.DiffAsync(null, true, default)).Error?.Code);
        Assert.Equal("git.diff_failed", (await r.Git.DiffPathsAsync(["a.txt"], true, default)).Error?.Code);
        Assert.Equal("git.diff_failed", (await r.Git.DiffAllAsync(default)).Error?.Code);
        Assert.Equal("git.add_failed", (await r.Git.CommitAsync("m", null, default)).Error?.Code);
        Assert.Equal("git.branch_failed", (await r.Git.CreateBranchAsync("feature", default)).Error?.Code);
        Assert.False(Directory.Exists(r.Path_(".git")));
    }

    [Fact]
    public async Task A_working_directory_that_does_not_exist_is_not_a_repository_and_cannot_be_initialised()
    {
        using var r = new TestRepo();
        Directory.Delete(r.Root);
        Assert.False(await r.Git.IsRepositoryAsync(default));
        Assert.Equal("git.no_directory", (await r.Git.InitAsync(default)).Error?.Code);
        Assert.False(Directory.Exists(r.Root));
    }

    [Fact]
    public async Task Init_excludes_secret_files_whose_names_contain_ignore_syntax()
    {
        if (OperatingSystem.IsWindows()) return;                                       // '*', '?' and a trailing space are not valid in Windows file names
        using var r = new TestRepo();
        r.Write("ok.txt", "fine");
        r.Write("keys/a[1].pem", "x");
        r.Write("keys/b*.key", "x");
        r.Write("keys/c?.pfx", "x");
        r.Write("keys/back\\slash.pem", "x");
        r.Write("conf/.env.local ", "A=1");
        r.Write("keys/a1.txt", "not a secret");                                        // what an unescaped "a[1]" pattern would hit instead
        var init = (await r.Git.InitAsync(default)).Value;

        string[] secrets = ["conf/.env.local ", "keys/a[1].pem", "keys/b*.key", "keys/back\\slash.pem", "keys/c?.pfx"];
        Assert.Equal(secrets, init.ExcludedSecretFiles.Order(StringComparer.Ordinal));
        var committed = r.Run("ls-tree", "-r", "-z", "--name-only", "HEAD").Split('\0', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["keys/a1.txt", "ok.txt"], committed.Order(StringComparer.Ordinal));
        Assert.Empty((await r.Git.StatusAsync(default)).Value.Entries);
        // every secret is still on disk
        foreach (var s in secrets) Assert.True(r.Exists(s), s);
    }

    [Fact]
    public async Task Init_adds_its_exclude_lines_once_and_keeps_what_the_user_wrote_there()
    {
        using var r = new TestRepo();
        r.Run("init", "-q");
        File.WriteAllText(r.Path_(".git/info/exclude"), "# mine\n*.local");            // no final line feed
        r.Write(".env", "A=1");
        r.Write("x.local", "ignored by the user");
        r.Write("ok.txt", "fine");
        var init = (await r.Git.InitAsync(default)).Value;
        Assert.True(init.AlreadyRepository);
        Assert.Equal([".env"], init.ExcludedSecretFiles);

        var exclude = File.ReadAllText(r.Path_(".git/info/exclude"));
        Assert.StartsWith("# mine\n*.local\n", exclude);
        Assert.EndsWith("/.env\n", exclude);
        Assert.Equal(["ok.txt"], r.Run("ls-tree", "-r", "--name-only", "HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries));

        // a later commit re-checks the file and has nothing to add
        r.Write("ok.txt", "changed");
        Assert.True((await r.Git.CommitAsync("change", null, default)).IsSuccess);
        Assert.Equal(exclude, File.ReadAllText(r.Path_(".git/info/exclude")));
    }

    [Fact]
    public async Task Init_fails_without_committing_anything_when_secrets_cannot_be_excluded()
    {
        if (OperatingSystem.IsWindows() || Root) return;
        using var r = new TestRepo();
        r.Run("init", "-q");
        r.Write(".env", "A=1");
        r.Write("ok.txt", "fine");
        // The agent-state lines are already there, so the only thing left to write is the secret; then the file is made read-only.
        File.WriteAllText(r.Path_(".git/info/exclude"), "# ass: agent state (never commit)\n**/.ass/sessions/\n**/.ass/memory/\n**/.ass/state/\n");
        File.SetUnixFileMode(r.Path_(".git/info/exclude"), UnixFileMode.UserRead);
        try
        {
            var init = await r.Git.InitAsync(default);
            Assert.Equal("git.exclude_failed", init.Error?.Code);
            Assert.Throws<InvalidOperationException>(() => r.Run("rev-parse", "--verify", "-q", "HEAD"));   // no baseline commit
            Assert.Equal("", r.Run("ls-files"));                                                           // and nothing staged
        }
        finally { File.SetUnixFileMode(r.Path_(".git/info/exclude"), UnixFileMode.UserRead | UnixFileMode.UserWrite); }
    }

    [Fact]
    public async Task Commit_validates_message_and_paths_before_touching_the_index()
    {
        using var r = new TestRepo();
        r.InitWithUser();
        r.Write("a.txt", "a");
        r.Run("add", "-A"); r.Run("commit", "-q", "-m", "base");
        r.Write("a.txt", "a2");
        r.Write("b.txt", "b");

        Assert.Equal("git.empty_message", (await r.Git.CommitAsync("  ", null, default)).Error?.Code);
        Assert.Equal("path.outside_root", (await r.Git.CommitAsync("m", ["a.txt", "../x"], default)).Error?.Code);
        Assert.Equal("path.outside_root", (await r.Git.CommitAsync("m", [".git/config"], default)).Error?.Code);
        Assert.Equal("path.outside_root", (await r.Git.CommitAsync("m", [""], default)).Error?.Code);
        Assert.Equal("", r.Run("diff", "--cached", "--name-only"));

        // an unchanged path has nothing to commit, although other files are modified; an empty list means everything
        r.Write("c.txt", "c");
        r.Run("add", "c.txt"); r.Run("commit", "-q", "-m", "c");
        Assert.Equal("git.nothing_to_commit", (await r.Git.CommitAsync("m", ["c.txt"], default)).Error?.Code);
        var all = await r.Git.CommitAsync("everything", [], default);
        Assert.True(all.IsSuccess, all.Error?.ToString());
        Assert.Equal(all.Value, r.Run("rev-parse", "HEAD").Trim());
        Assert.Equal(["a.txt", "b.txt"], r.Run("show", "--name-only", "--format=", "HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries).Order());
        Assert.Equal("Tester", r.Run("log", "-1", "--format=%an").Trim());
        Assert.Equal("git.nothing_to_commit", (await r.Git.CommitAsync("again", null, default)).Error?.Code);
    }

    [Fact]
    public async Task Commit_with_only_half_an_identity_configured_uses_the_fallback_identity()
    {
        using var r = new TestRepo();
        r.Run("init", "-q");
        r.Run("config", "user.name", "Only Name");
        r.Write("a.txt", "a");
        var c = await r.Git.CommitAsync("first", null, default);
        Assert.True(c.IsSuccess, c.Error?.ToString());
        Assert.Equal("Ass <ass@localhost>", r.Run("log", "-1", "--format=%an <%ae>").Trim());
    }

    [Fact]
    public async Task A_failing_commit_hook_is_reported_and_the_baseline_commit_skips_hooks()
    {
        if (OperatingSystem.IsWindows()) return;
        using var r = new TestRepo();
        r.InitWithUser();
        Directory.CreateDirectory(r.Path_(".git/hooks"));
        File.WriteAllText(r.Path_(".git/hooks/pre-commit"), "#!/bin/sh\necho hook says no >&2\nexit 1\n");
        File.SetUnixFileMode(r.Path_(".git/hooks/pre-commit"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        r.Write("a.txt", "a");

        var init = await r.Git.InitAsync(default);
        Assert.True(init.IsSuccess, init.Error?.ToString());
        Assert.NotNull(init.Value.BaselineCommit);

        r.Write("a.txt", "a2");
        var commit = await r.Git.CommitAsync("change", null, default);
        Assert.Equal("git.commit_failed", commit.Error?.Code);
        Assert.Contains("hook says no", commit.Error!.Message);
        Assert.Equal(init.Value.BaselineCommit, r.Run("rev-parse", "HEAD").Trim());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("-D")]
    [InlineData("--orphan")]
    [InlineData("a..b")]
    [InlineData("a b")]
    [InlineData("x.lock")]
    [InlineData("a~1")]
    [InlineData("@{-1}")]
    public async Task Branch_names_git_would_misread_are_rejected_and_the_branch_stays(string name)
    {
        using var r = new TestRepo();
        r.InitWithUser();
        r.Write("a.txt", "a");
        r.Run("add", "-A"); r.Run("commit", "-q", "-m", "base");
        var before = r.Run("rev-parse", "--abbrev-ref", "HEAD").Trim();
        Assert.Equal("git.invalid_branch", (await r.Git.CreateBranchAsync(name, default)).Error?.Code);
        Assert.Equal(before, r.Run("rev-parse", "--abbrev-ref", "HEAD").Trim());
        Assert.Single(r.Run("branch", "--list").Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task Creating_a_branch_that_exists_fails_and_does_not_switch()
    {
        using var r = new TestRepo();
        r.InitWithUser();
        r.Write("a.txt", "a");
        r.Run("add", "-A"); r.Run("commit", "-q", "-m", "base");
        var main = r.Run("rev-parse", "--abbrev-ref", "HEAD").Trim();
        r.Run("branch", "taken");
        Assert.Equal("git.branch_failed", (await r.Git.CreateBranchAsync("taken", default)).Error?.Code);
        Assert.Equal(main, r.Run("rev-parse", "--abbrev-ref", "HEAD").Trim());
        Assert.True((await r.Git.CreateBranchAsync("feature/new-one", default)).IsSuccess);
        Assert.Equal("feature/new-one", r.Run("rev-parse", "--abbrev-ref", "HEAD").Trim());
    }

    [Fact]
    public async Task Diff_of_one_path_is_limited_to_it_and_literal_even_when_it_looks_like_a_pattern()
    {
        if (OperatingSystem.IsWindows()) return;
        using var r = new TestRepo();
        r.InitWithUser();
        r.Write("a.txt", "a\n"); r.Write("b.txt", "b\n"); r.Write("*.txt", "star\n");
        r.Run("add", "-A"); r.Run("commit", "-q", "-m", "base");
        r.Write("a.txt", "a2\n"); r.Write("b.txt", "b2\n"); r.Write("*.txt", "star2\n");

        var star = (await r.Git.DiffAsync("*.txt", false, default)).Value;
        Assert.Contains("+star2", star);
        Assert.DoesNotContain("+a2", star);
        Assert.DoesNotContain("+b2", star);
        // an absolute path inside the repository is accepted; a path in the working tree that does not exist gives an empty diff
        Assert.Contains("+a2", (await r.Git.DiffAsync(r.Path_("a.txt"), false, default)).Value);
        Assert.Equal("", (await r.Git.DiffAsync("nope.txt", false, default)).Value);
        Assert.Equal("", (await r.Git.DiffAsync("a.txt", true, default)).Value);
    }
}

public class GitCliPathTests
{
    private static GitCli Cli(TestRepo r, Action<GitOptions>? configure = null)
    {
        var o = new GitOptions { WorkingDirectory = r.Root };
        configure?.Invoke(o);
        return new GitCli(o);
    }

    [Fact]
    public void Normalize_relative_accepts_paths_inside_and_rejects_escapes_and_the_git_directory()
    {
        using var r = new TestRepo();
        var git = Cli(r);
        var root = Path.GetFullPath(r.Root);

        Assert.Equal("a.txt", git.NormalizeRelative("a.txt"));
        Assert.Equal("src/a.cs", git.NormalizeRelative("src/sub/../a.cs"));
        Assert.Equal("src/a.cs", git.NormalizeRelative(Path.Combine(root, "src", "a.cs")));
        Assert.Equal(".", git.NormalizeRelative("."));
        Assert.Equal(".", git.NormalizeRelative(root));
        Assert.Equal(".gitignore", git.NormalizeRelative(".gitignore"));
        Assert.Equal(".github/x.yml", git.NormalizeRelative(".github/x.yml"));
        Assert.Equal("sub/.git/config", git.NormalizeRelative("sub/.git/config"));      // git itself refuses nested git directories

        foreach (var bad in new[] { "", "  ", "a\0b", "..", "../x", "a/../../x", root + "-sibling/x", Path.GetDirectoryName(root)!, ".git", ".git/config", "src/../.git/hooks/pre-commit", Path.Combine(root, ".git") })
            Assert.Null(git.NormalizeRelative(bad));
    }

    [Fact]
    public void Working_directory_is_absolute_whatever_form_was_configured()
    {
        using var r = new TestRepo();
        var git = new GitCli(new GitOptions { WorkingDirectory = Path.Combine(r.Root, "sub", "..") });
        Assert.Equal(Path.GetFullPath(r.Root), git.WorkingDirectory);
        Assert.Equal("a.txt", git.NormalizeRelative("a.txt"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Zero_or_infinite_timeout_means_no_limit(int milliseconds)
    {
        using var r = new TestRepo();
        r.InitWithUser();
        var git = Cli(r, o => o.CommandTimeout = TimeSpan.FromMilliseconds(milliseconds));
        var o = await git.RunAsync(default, "rev-parse", "--is-inside-work-tree");
        Assert.True(o.Ok);
        Assert.Equal("true", o.Stdout.Trim());
    }

    [Fact]
    public async Task Given_variables_and_standard_input_reach_git()
    {
        using var r = new TestRepo();
        r.InitWithUser();
        var git = Cli(r);
        // An explicitly passed variable does apply, and standard input is delivered.
        var hash = await git.RunAsync(["hash-object", "--stdin"], default, stdin: "hello\n");
        Assert.Equal("ce013625030ba8dba906f756967f9e9ca394464a", hash.Stdout.Trim());
        var index = r.Path_(".git/explicit-index");
        r.Write("a.txt", "a");
        Assert.True((await git.RunAsync(["add", "a.txt"], default, new Dictionary<string, string> { ["GIT_INDEX_FILE"] = index })).Ok);
        Assert.True(File.Exists(index));
        Assert.Equal("", r.Run("ls-files"));                                             // the repository's own index was not used
    }

    [Fact]
    public async Task A_failing_command_returns_its_exit_code_and_error_text()
    {
        using var r = new TestRepo();
        r.InitWithUser();
        var o = await Cli(r).RunAsync(default, "rev-parse", "--verify", "no-such-ref");
        Assert.False(o.Ok);
        Assert.NotEqual(0, o.ExitCode);
        Assert.Contains("fatal", o.Stderr);
        Assert.Equal(o.Stderr.Trim(), o.Error.Trim());
    }
}

/// <summary>Changes git's own variables for the whole test process, so nothing else may run git meanwhile.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessEnvironmentCollection
{
    public const string Name = "process environment";
}

[Collection(ProcessEnvironmentCollection.Name)]
public class GitCliEnvironmentTests
{
    [Fact]
    public async Task Inherited_git_environment_cannot_redirect_the_repository()
    {
        using var r = new TestRepo();
        using var other = new TestRepo();
        r.InitWithUser();
        other.InitWithUser();
        var git = new GitCli(new GitOptions { WorkingDirectory = r.Root });
        string[] names = ["GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE"];
        var saved = names.Select(Environment.GetEnvironmentVariable).ToArray();
        try
        {
            Environment.SetEnvironmentVariable("GIT_DIR", other.Path_(".git"));
            Environment.SetEnvironmentVariable("GIT_WORK_TREE", other.Root);
            Environment.SetEnvironmentVariable("GIT_INDEX_FILE", other.Path_(".git/other-index"));
            Assert.Equal(Path.Combine(Path.GetFullPath(r.Root), ".git"), (await git.RunAsync(default, "rev-parse", "--absolute-git-dir")).Stdout.Trim());
        }
        finally
        {
            for (var i = 0; i < names.Length; i++) Environment.SetEnvironmentVariable(names[i], saved[i]);
        }
    }
}

public class AgentStateExcludeTests
{
    [Fact]
    public async Task A_read_only_exclude_file_does_not_break_commits_or_checkpoints()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        using var r = new TestRepo();
        r.InitWithUser();
        r.Write("a.txt", "a");
        r.Run("add", "-A"); r.Run("commit", "-q", "-m", "base");
        var exclude = r.Path_(".git/info/exclude");
        File.WriteAllText(exclude, "# read-only, without the agent's lines\n");
        File.SetUnixFileMode(exclude, UnixFileMode.UserRead);
        try
        {
            r.Write("a.txt", "a2");
            var cp = await r.Checkpoints.CreateAsync("c", default);
            Assert.True(cp.IsSuccess, cp.Error?.ToString());
            var commit = await r.Git.CommitAsync("change", null, default);
            Assert.True(commit.IsSuccess, commit.Error?.ToString());
            Assert.Equal("# read-only, without the agent's lines\n", File.ReadAllText(exclude));
        }
        finally { File.SetUnixFileMode(exclude, UnixFileMode.UserRead | UnixFileMode.UserWrite); }

        // as soon as the file can be written again the lines are added
        r.Write("a.txt", "a3");
        Assert.True((await r.Git.CommitAsync("again", null, default)).IsSuccess);
        Assert.Contains("**/.ass/sessions/", File.ReadAllText(exclude));
    }
}
