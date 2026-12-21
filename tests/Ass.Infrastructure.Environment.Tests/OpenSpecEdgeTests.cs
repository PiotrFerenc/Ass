namespace Ass.Infrastructure.Environment.Tests;

public class OpenSpecEdgeTests : IDisposable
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
    private static string R(string name, string what = "work") => string.Format(Req, name, what);

    private void BaseSpec(string capability = "auth") => _dir.Write($"openspec/specs/{capability}/spec.md",
        $"# {capability} Specification\n\n## Purpose\nLogin.\n\n## Requirements\n\n" + R("Login", "log users in") + "\n" + R("Logout", "log users out"));

    private void Change(string id, string delta, string? tasks = "- [x] 1.1 a\n", string capability = "auth")
    {
        _dir.Write($"openspec/changes/{id}/proposal.md", "## Why\nx\n");
        if (tasks is not null) _dir.Write($"openspec/changes/{id}/tasks.md", tasks);
        _dir.Write($"openspec/changes/{id}/specs/{capability}/spec.md", delta);
    }

    private async Task<List<string>> Issues(string id) => (await Svc().ValidateAsync(id, default)).Value.Single().Issues.Select(i => i.Message).ToList();

    [Fact]
    public async Task Validate_without_an_id_checks_every_active_change_in_name_order_and_skips_the_archive()
    {
        Assert.Empty((await Svc().ValidateAsync(null, default)).Value);       // no openspec directory yet: nothing to validate

        BaseSpec();
        Change("b-good", "## ADDED Requirements\n" + R("Two factor"));
        Change("a-bad", "## ADDED Requirements\n" + R("Login"));
        _dir.Write("openspec/changes/archive/2026-01-01-old/proposal.md", "x");

        var all = (await Svc().ValidateAsync(null, default)).Value;
        Assert.Equal(["a-bad", "b-good"], all.Select(v => v.ChangeId));
        Assert.Equal("openspec/changes/a-bad/specs/auth/spec.md", all[0].Issues.Single().Path);
        Assert.Empty(all[1].Issues);
    }

    [Fact]
    public async Task Openspec_directory_that_is_a_link_out_of_the_workspace_is_refused_everywhere()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Path.Combine(_dir.Outside, "changes", "evil", "specs", "auth"));
        File.WriteAllText(Path.Combine(_dir.Outside, "changes", "evil", "proposal.md"), "x");
        File.WriteAllText(Path.Combine(_dir.Outside, "changes", "evil", "specs", "auth", "spec.md"), "## ADDED Requirements\n" + R("X"));
        Directory.CreateSymbolicLink(_dir.InRoot("openspec"), _dir.Outside);

        Assert.Equal("path.outside_root", (await Svc().ListAsync(default)).Error!.Code);
        Assert.Equal("path.outside_root", (await Svc().ValidateAsync(null, default)).Error!.Code);
        Assert.Equal("path.outside_root", (await Svc().ValidateAsync("evil", default)).Error!.Code);
        Assert.Equal("path.outside_root", (await Svc().ArchiveAsync("evil", true, default)).Error!.Code);
        Assert.True(Directory.Exists(Path.Combine(_dir.Outside, "changes", "evil")));
        Assert.False(Directory.Exists(Path.Combine(_dir.Outside, "specs")));
    }

    [Fact]
    public async Task Archive_never_writes_a_spec_through_a_link_that_leaves_the_workspace()
    {
        if (OperatingSystem.IsWindows()) return;
        var victim = Path.Combine(_dir.Outside, "victim.md");
        File.WriteAllText(victim, "# auth Specification\n\n## Requirements\n\n" + R("Login"));
        Directory.CreateDirectory(_dir.InRoot("openspec/specs/auth"));
        File.CreateSymbolicLink(_dir.InRoot("openspec/specs/auth/spec.md"), victim);
        Change("add", "## ADDED Requirements\n" + R("Two factor"));

        var r = await Svc().ArchiveAsync("add", false, default);
        Assert.Equal("path.outside_root", r.Error!.Code);
        Assert.DoesNotContain("Two factor", File.ReadAllText(victim));
        Assert.True(Directory.Exists(_dir.InRoot("openspec/changes/add")));
        Assert.False(Directory.Exists(_dir.InRoot("openspec/changes/archive")));
    }

    [Fact]
    public async Task Linked_capability_and_change_directories_are_not_listed()
    {
        if (OperatingSystem.IsWindows()) return;
        BaseSpec();
        Change("real", "## ADDED Requirements\n" + R("X"));
        Directory.CreateDirectory(Path.Combine(_dir.Outside, "cap"));
        File.WriteAllText(Path.Combine(_dir.Outside, "cap", "spec.md"), R("Outside"));
        Directory.CreateSymbolicLink(_dir.InRoot("openspec/specs/linked"), Path.Combine(_dir.Outside, "cap"));
        Directory.CreateSymbolicLink(_dir.InRoot("openspec/changes/linked"), _dir.InRoot("openspec/changes/real"));
        Directory.CreateSymbolicLink(_dir.InRoot("openspec/changes/real/specs/linked"), Path.Combine(_dir.Outside, "cap"));

        var o = (await Svc().ListAsync(default)).Value;
        Assert.Equal(["auth"], o.Specs.Select(s => s.Capability));
        Assert.Equal(["real"], o.Changes.Select(c => c.Id));
        Assert.Equal(["auth"], o.Changes.Single().Capabilities);
    }

    [Fact]
    public async Task List_counts_tasks_in_every_checkbox_style_and_tolerates_incomplete_folders()
    {
        BaseSpec();
        Directory.CreateDirectory(_dir.InRoot("openspec/specs/no-spec-file"));
        Change("mixed", "## ADDED Requirements\n" + R("X"), "## 1. Work\r\n- [x] done\r\n* [X] also done\r\n  - [ ] nested open\r\n- [] not a task\r\n- [y] not a task\r\ntext [x] not a task\r\n-[x] not a task\r\n");
        Directory.CreateDirectory(_dir.InRoot("openspec/changes/bare"));
        Directory.CreateDirectory(_dir.InRoot("openspec/changes/mixed/specs/empty-cap"));

        var o = (await Svc().ListAsync(default)).Value;
        Assert.Equal([("auth", 2)], o.Specs.Select(s => (s.Capability, s.Requirements)));
        Assert.Equal([("bare", false, 0, 0), ("mixed", true, 2, 3)], o.Changes.Select(c => (c.Id, c.HasProposal, c.TasksDone, c.TasksTotal)));
        Assert.Empty(o.Changes[0].Capabilities);
        Assert.Equal(["auth"], o.Changes[1].Capabilities);
    }

    [Fact]
    public async Task Requirement_headers_inside_code_fences_are_text_not_requirements()
    {
        _dir.Write("openspec/specs/docs/spec.md",
            "# docs Specification\n\n## Requirements\n\n" + R("Real") + "\n```markdown\n### Requirement: Example only\n## Not a section\n```\n\n" + R("Second") + "\n## Appendix\n### Requirement: In the tail\n");
        var o = (await Svc().ListAsync(default)).Value;
        Assert.Equal(2, o.Specs.Single().Requirements);

        Change("fenced", "## ADDED Requirements\n" + R("New") + "\n```\n## REMOVED Requirements\n### Requirement: Real\n```\n", capability: "docs");
        var r = (await Svc().ArchiveAsync("fenced", false, default)).Value;
        Assert.Equal((1, 0, 0, 0), (r.Added, r.Modified, r.Removed, r.Renamed));
        var spec = File.ReadAllText(_dir.InRoot("openspec/specs/docs/spec.md"));
        Assert.Contains("### Requirement: Real\n", spec);
        Assert.Contains("```markdown\n### Requirement: Example only\n## Not a section\n```", spec);
        // the new requirement goes after the existing ones and before the section that follows them; the fenced lines travel with it
        Assert.True(spec.IndexOf("### Requirement: Second", StringComparison.Ordinal) < spec.IndexOf("### Requirement: New", StringComparison.Ordinal));
        Assert.True(spec.IndexOf("### Requirement: New", StringComparison.Ordinal) < spec.IndexOf("## Appendix", StringComparison.Ordinal));
        Assert.EndsWith("## Appendix\n### Requirement: In the tail\n", spec);
    }

    [Fact]
    public async Task Validate_reports_duplicates_bad_capability_names_missing_delta_files_and_empty_deltas()
    {
        BaseSpec();
        Change("messy", "## ADDED Requirements\n" + R("Twice") + "\n## MODIFIED Requirements\n" + R(" twice ") + "\n## REMOVED Requirements\n### Requirement: Logout\n");
        _dir.Write("openspec/changes/messy/specs/Bad_Name/spec.md", "## ADDED Requirements\n" + R("X"));
        Directory.CreateDirectory(_dir.InRoot("openspec/changes/messy/specs/no-file"));
        _dir.Write("openspec/changes/messy/specs/no-delta/spec.md", "# Just prose\n\n### Requirement: Outside any section\nThe system SHALL x.\n\n## Something Else\n" + R("Ignored"));

        var issues = (await Svc().ValidateAsync("messy", default)).Value.Single().Issues;
        Assert.Contains(issues, i => i.Path == "openspec/changes/messy/specs/Bad_Name/spec.md" && i.Message == "Capability folder 'Bad_Name' must be lowercase kebab-case.");
        Assert.Contains(issues, i => i.Path == "openspec/changes/messy/specs/no-file/spec.md" && i.Message == "Missing spec.md.");
        Assert.Contains(issues, i => i.Path == "openspec/changes/messy/specs/no-delta/spec.md" && i.Message.StartsWith("No delta found"));
        Assert.Contains(issues, i => i.Path == "openspec/changes/messy/specs/auth/spec.md" && i.Message == "Requirement 'TWICE' appears more than once in this delta.");
        Assert.Contains(issues, i => i.Message.StartsWith("MODIFIED: requirement 'twice' does not exist in the spec."));
        Assert.Equal(5, issues.Count);

        // an invalid change is never archived, whatever the task state
        var archive = await Svc().ArchiveAsync("messy", true, default);
        Assert.Equal("openspec.invalid", archive.Error!.Code);
        Assert.Contains("- openspec/changes/messy/specs/no-file/spec.md: Missing spec.md.", archive.Error.Message);
        Assert.Contains("Logout", File.ReadAllText(_dir.InRoot("openspec/specs/auth/spec.md")));
    }

    [Fact]
    public async Task Renames_need_an_existing_source_a_free_target_and_a_complete_pair()
    {
        BaseSpec();
        Change("ren", "## RENAMED Requirements\n- FROM: `### Requirement: Ghost`\n- TO: `### Requirement: Spirit`\n- FROM: `### Requirement: Login`\n- TO: `### Requirement: logout`\n");
        Assert.Equal(["RENAMED: requirement 'Ghost' does not exist in the spec.", "RENAMED: requirement 'logout' already exists."], await Issues("ren"));

        // a TO without a FROM, a FROM without a TO and unrelated lines make no rename: the delta is empty
        Change("half", "## RENAMED Requirements\nsome text\n- TO: `### Requirement: Orphan`\n- FROM: `### Requirement: Login`\n");
        Assert.StartsWith("No delta found", (await Issues("half")).Single());

        // plain (unquoted, lower-case keyword) lines work, and the renamed requirement keeps its body and position
        Change("ok", "## renamed requirements\nfrom: ### Requirement: Login\nto: ### Requirement: Sign in\n");
        var r = (await Svc().ArchiveAsync("ok", false, default)).Value;
        Assert.Equal((0, 0, 0, 1), (r.Added, r.Modified, r.Removed, r.Renamed));
        var spec = File.ReadAllText(_dir.InRoot("openspec/specs/auth/spec.md"));
        Assert.Contains("### Requirement: Sign in\nThe system SHALL log users in.", spec);
        Assert.DoesNotContain("Requirement: Login", spec);
        Assert.True(spec.IndexOf("Sign in", StringComparison.Ordinal) < spec.IndexOf("Requirement: Logout", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_delta_for_a_spec_that_does_not_exist_may_only_add()
    {
        Change("fresh", "## MODIFIED Requirements\n" + R("A") + "\n## REMOVED Requirements\n### Requirement: B\n\n## RENAMED Requirements\n- FROM: `### Requirement: C`\n- TO: `### Requirement: D`\n", capability: "billing");
        var issues = await Issues("fresh");
        Assert.Equal(3, issues.Count);
        Assert.All(issues, m => Assert.Contains("(the spec 'billing' does not exist yet; a new spec can only use ADDED)", m));
        Assert.Equal("openspec.invalid", (await Svc().ArchiveAsync("fresh", false, default)).Error!.Code);
        Assert.False(Directory.Exists(_dir.InRoot("openspec/specs")));
    }

    [Fact]
    public async Task Archive_handles_crlf_several_capabilities_and_a_change_without_tasks_file()
    {
        BaseSpec();
        File.WriteAllText(_dir.InRoot("openspec/specs/auth/spec.md"), File.ReadAllText(_dir.InRoot("openspec/specs/auth/spec.md")).Replace("\n", "\r\n"));
        Change("multi", ("## MODIFIED Requirements\n" + R("LOGIN", "log users in quickly") + "\n\n\n").Replace("\n", "\r\n"), tasks: null);
        _dir.Write("openspec/changes/multi/specs/billing/spec.md", "## ADDED Requirements\n" + R("Invoice") + "\n" + R("Refund"));

        var r = (await Svc().ArchiveAsync("multi", false, default)).Value;
        Assert.Equal(["openspec/specs/auth/spec.md", "openspec/specs/billing/spec.md"], r.UpdatedSpecs);
        Assert.Equal((2, 1, 0, 0), (r.Added, r.Modified, r.Removed, r.Renamed));

        var auth = File.ReadAllText(_dir.InRoot("openspec/specs/auth/spec.md"));
        Assert.DoesNotContain("\r", auth);
        // matched ignoring case, replaced in place with the delta's spelling, trailing blank lines dropped
        Assert.Contains("## Requirements\n\n### Requirement: LOGIN\nThe system SHALL log users in quickly.\n", auth);
        Assert.Contains("- **THEN** y\n\n### Requirement: Logout\n", auth);
        Assert.EndsWith("- **THEN** y\n", auth);
        var billing = File.ReadAllText(_dir.InRoot("openspec/specs/billing/spec.md"));
        Assert.StartsWith("# billing Specification\n\n## Purpose\nTBD - created by archiving change multi. Update Purpose after archive.\n\n## Requirements\n\n### Requirement: Invoice\n", billing);
        Assert.Contains("\n\n### Requirement: Refund\n", billing);
        Assert.True(File.Exists(_dir.InRoot("openspec/changes/archive/2026-12-19-multi/specs/billing/spec.md")));
    }

    [Theory]
    [InlineData("Add-Thing")]
    [InlineData("a--b")]
    [InlineData("-a")]
    [InlineData("a/b")]
    [InlineData("archive/2026-01-01-old")]
    [InlineData("")]
    public async Task Archive_rejects_ids_that_are_not_kebab_case(string id)
    {
        var r = await Svc().ArchiveAsync(id, true, default);
        Assert.Equal("openspec.invalid_id", r.Error!.Code);
        Assert.Contains($"'{id}' is not a valid id", r.Error.Message);
    }

    [Fact]
    public async Task Archive_of_an_unknown_change_fails_and_an_io_failure_leaves_the_change_in_place()
    {
        Assert.Equal("openspec.change_not_found", (await Svc().ArchiveAsync("nope", true, default)).Error!.Code);

        // The spec's folder cannot be created because a file is in the way.
        _dir.Write("openspec/specs/billing", "not a directory");
        Change("blocked", "## ADDED Requirements\n" + R("Invoice"), capability: "billing");
        var r = await Svc().ArchiveAsync("blocked", false, default);
        Assert.Equal("openspec.io", r.Error!.Code);
        Assert.StartsWith("Archiving failed: ", r.Error.Message);
        Assert.True(File.Exists(_dir.InRoot("openspec/changes/blocked/proposal.md")));
        Assert.False(Directory.Exists(_dir.InRoot("openspec/changes/archive")));
        Assert.Equal("not a directory", File.ReadAllText(_dir.InRoot("openspec/specs/billing")));
    }
}
