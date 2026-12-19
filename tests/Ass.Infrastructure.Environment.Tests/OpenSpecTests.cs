namespace Ass.Infrastructure.Environment.Tests;

public class OpenSpecTests : IDisposable
{
    private readonly TestDir _dir = new();
    public void Dispose() => _dir.Dispose();

    private OpenSpecService Svc() => new(_dir.Workspace(), new FixedClock());

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private const string Req = "### Requirement: {0}\nThe system SHALL {1}.\n\n#### Scenario: ok\n- **WHEN** x\n- **THEN** y\n";

    private void BaseSpec() => _dir.Write("openspec/specs/auth/spec.md",
        "# auth Specification\n\n## Purpose\nLogin.\n\n## Requirements\n\n" + string.Format(Req, "Login", "log users in") + "\n" + string.Format(Req, "Logout", "log users out"));

    private void Change(string id, string delta, string tasks = "- [x] 1.1 a\n", bool proposal = true)
    {
        if (proposal) _dir.Write($"openspec/changes/{id}/proposal.md", "## Why\nx\n");
        _dir.Write($"openspec/changes/{id}/tasks.md", tasks);
        _dir.Write($"openspec/changes/{id}/specs/auth/spec.md", delta);
    }

    [Fact]
    public async Task List_without_openspec_directory_says_not_initialized()
    {
        Assert.Equal("openspec.not_initialized", (await Svc().ListAsync(default)).Error!.Code);
    }

    [Fact]
    public async Task List_shows_specs_changes_and_task_progress_but_not_the_archive()
    {
        BaseSpec();
        Change("add-2fa", "## ADDED Requirements\n" + string.Format(Req, "Two factor", "ask for a code"), "- [x] 1.1 a\n- [ ] 1.2 b\n");
        _dir.Write("openspec/changes/archive/2026-01-01-old/proposal.md", "x");

        var o = (await Svc().ListAsync(default)).Value;
        Assert.Equal(("auth", 2), (o.Specs.Single().Capability, o.Specs.Single().Requirements));
        var c = o.Changes.Single();
        Assert.Equal(("add-2fa", true, 1, 2), (c.Id, c.HasProposal, c.TasksDone, c.TasksTotal));
        Assert.Equal(["auth"], c.Capabilities);
    }

    [Fact]
    public async Task Validate_reports_missing_proposal_normative_word_scenario_and_unknown_targets()
    {
        BaseSpec();
        Change("bad", "## ADDED Requirements\n### Requirement: Weak\nIt does things.\n\n## MODIFIED Requirements\n" + string.Format(Req, "Nope", "x")
            + "\n## REMOVED Requirements\n### Requirement: Ghost\n", proposal: false);
        var issues = (await Svc().ValidateAsync("bad", default)).Value.Single().Issues.Select(i => i.Message).ToList();
        Assert.Contains(issues, m => m.Contains("proposal.md"));
        Assert.Contains(issues, m => m.Contains("'Weak' must state a normative"));
        Assert.Contains(issues, m => m.Contains("'Weak' needs at least one"));
        Assert.Contains(issues, m => m.Contains("MODIFIED: requirement 'Nope' does not exist"));
        Assert.Contains(issues, m => m.Contains("REMOVED: requirement 'Ghost' does not exist"));
    }

    [Fact]
    public async Task Validate_rejects_added_that_exists_and_a_change_without_deltas_and_bad_ids()
    {
        BaseSpec();
        Change("dup", "## ADDED Requirements\n" + string.Format(Req, "login", "again"));
        Assert.Contains("already exists", (await Svc().ValidateAsync("dup", default)).Value.Single().Issues.Single().Message);

        _dir.Write("openspec/changes/empty/proposal.md", "x");
        Assert.Contains("no spec deltas", (await Svc().ValidateAsync("empty", default)).Value.Single().Issues.Single().Message);

        Assert.Equal("openspec.invalid_id", (await Svc().ValidateAsync("../x", default)).Error!.Code);
        Assert.Equal("openspec.change_not_found", (await Svc().ValidateAsync("zzz", default)).Error!.Code);
    }

    [Fact]
    public async Task Archive_merges_all_four_delta_kinds_and_moves_the_change()
    {
        BaseSpec();
        Change("rework", "## ADDED Requirements\n" + string.Format(Req, "Two factor", "ask for a code")
            + "\n## MODIFIED Requirements\n" + string.Format(Req, "Login", "log users in with a password")
            + "\n## REMOVED Requirements\n### Requirement: Logout\n**Reason**: gone\n"
            + "\n## RENAMED Requirements\n- FROM: `### Requirement: Login`\n- TO: `### Requirement: Sign in`\n");
        // after the rename the modification must use the new name
        var first = await Svc().ArchiveAsync("rework", false, default);
        Assert.Equal("openspec.invalid", first.Error!.Code);
        Assert.Contains("MODIFIED: requirement 'Login' does not exist", first.Error.Message);
        Assert.True(Directory.Exists(_dir.InRoot("openspec/changes/rework")));   // nothing moved

        Change("rework", "## ADDED Requirements\n" + string.Format(Req, "Two factor", "ask for a code")
            + "\n## MODIFIED Requirements\n" + string.Format(Req, "Sign in", "log users in with a password")
            + "\n## REMOVED Requirements\n### Requirement: Logout\n**Reason**: gone\n"
            + "\n## RENAMED Requirements\n- FROM: `### Requirement: Login`\n- TO: `### Requirement: Sign in`\n");
        var r = (await Svc().ArchiveAsync("rework", false, default)).Value;

        Assert.Equal("openspec/changes/archive/2026-12-19-rework", r.ArchivedTo);
        Assert.Equal((1, 1, 1, 1), (r.Added, r.Modified, r.Removed, r.Renamed));
        Assert.Equal(["openspec/specs/auth/spec.md"], r.UpdatedSpecs);
        Assert.False(Directory.Exists(_dir.InRoot("openspec/changes/rework")));
        Assert.True(File.Exists(_dir.InRoot("openspec/changes/archive/2026-12-19-rework/proposal.md")));

        var spec = File.ReadAllText(_dir.InRoot("openspec/specs/auth/spec.md"));
        Assert.Contains("## Purpose\nLogin.", spec);
        Assert.Contains("### Requirement: Sign in\nThe system SHALL log users in with a password.", spec);
        Assert.Contains("### Requirement: Two factor", spec);
        Assert.DoesNotContain("Logout", spec);
        Assert.True(spec.IndexOf("Sign in", StringComparison.Ordinal) < spec.IndexOf("Two factor", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Archive_creates_a_new_spec_for_an_unknown_capability()
    {
        _dir.Write("openspec/changes/new-cap/proposal.md", "x");
        _dir.Write("openspec/changes/new-cap/specs/billing/spec.md", "## ADDED Requirements\n" + string.Format(Req, "Invoice", "issue invoices"));
        Assert.True((await Svc().ArchiveAsync("new-cap", false, default)).IsSuccess);
        var spec = File.ReadAllText(_dir.InRoot("openspec/specs/billing/spec.md"));
        Assert.StartsWith("# billing Specification", spec);
        Assert.Contains("## Requirements\n\n### Requirement: Invoice", spec);
    }

    [Fact]
    public async Task Archive_refuses_open_tasks_unless_allowed_and_keeps_following_sections()
    {
        BaseSpec();
        File.AppendAllText(_dir.InRoot("openspec/specs/auth/spec.md"), "\n## Notes\nkeep me\n");
        Change("open", "## ADDED Requirements\n" + string.Format(Req, "Two factor", "ask"), "- [ ] 1.1 todo\n");

        Assert.Equal("openspec.tasks_open", (await Svc().ArchiveAsync("open", false, default)).Error!.Code);
        Assert.True(Directory.Exists(_dir.InRoot("openspec/changes/open")));

        Assert.True((await Svc().ArchiveAsync("open", true, default)).IsSuccess);
        var spec = File.ReadAllText(_dir.InRoot("openspec/specs/auth/spec.md"));
        Assert.True(spec.IndexOf("Two factor", StringComparison.Ordinal) < spec.IndexOf("## Notes", StringComparison.Ordinal));
        Assert.EndsWith("## Notes\nkeep me\n", spec);
    }

    [Fact]
    public async Task Archive_fails_when_the_dated_archive_folder_already_exists()
    {
        BaseSpec();
        Change("again", "## ADDED Requirements\n" + string.Format(Req, "X", "x"));
        _dir.Write("openspec/changes/archive/2026-12-19-again/proposal.md", "x");
        Assert.Equal("openspec.archive_exists", (await Svc().ArchiveAsync("again", false, default)).Error!.Code);
        Assert.DoesNotContain("Requirement: X", File.ReadAllText(_dir.InRoot("openspec/specs/auth/spec.md")));
    }
}
