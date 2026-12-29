using System.Globalization;
using Ass.Application.Abstractions;
using Ass.Cli.Adapters;
using Spectre.Console;

namespace Ass.Cli.Ui.Commands;

/// <summary>Collaborators of the git/usage/memory slash commands. Every member is optional; a command that lacks one says so.</summary>
public sealed class SlashServices
{
    public IGitOperations? Git { get; init; }
    public ILineReader? Input { get; init; }
    public SessionUsage? Usage { get; init; }
    public IProjectMemory? Memory { get; init; }
    public IProjectMemoryStore? MemoryStore { get; init; }
    public IEditorLauncher? Editor { get; init; }
    public ICommitMessageGenerator? CommitMessages { get; init; }
    public ILessonStore? Lessons { get; init; }
    public ILessonLearner? Learner { get; init; }
    public SessionJournal? Journal { get; init; }
    public ILessonHealth? LessonHealth { get; init; }
    public ISharedLessons? SharedLessons { get; init; }
    public Ass.Cli.Hosting.SecretRegistry? Secrets { get; init; }
    public ISettingsProvider? Settings { get; init; }
    /// <summary>Environment variables (replaced in tests).</summary>
    public Func<string, string?> ReadEnvironment { get; init; } = Environment.GetEnvironmentVariable;
    public ToolOutputLog? Outputs { get; init; }
}

public sealed record DiffStatEntry(string Path, int Added, int Removed);

public static class DiffStat
{
    /// <summary>Per-file +/- counts of a unified diff (several diffs may be concatenated; the same file is summed).</summary>
    public static IReadOnlyList<DiffStatEntry> Compute(string? diff) => Compute([diff]);

    /// <summary>The same for several diffs, read one after another without joining them.</summary>
    public static IReadOnlyList<DiffStatEntry> Compute(params ReadOnlySpan<string?> diffs)
    {
        var map = new Dictionary<string, (int A, int R)>(StringComparer.Ordinal);
        var order = new List<string>();
        string? cur = null;
        var inHunk = false;
        foreach (var diff in diffs)
        {
            foreach (var line in diff.AsSpan().EnumerateLines())
            {
                if (line.StartsWith("diff --git ", StringComparison.Ordinal))
                {
                    var idx = line.LastIndexOf(" b/", StringComparison.Ordinal);
                    cur = (idx >= 0 ? line[(idx + 3)..] : line["diff --git ".Length..]).ToString();
                    if (!map.ContainsKey(cur)) { map[cur] = (0, 0); order.Add(cur); }
                    inHunk = false;
                }
                else if (line.StartsWith("@@", StringComparison.Ordinal)) inHunk = true;
                else if (cur is not null && inHunk)
                {
                    var (a, r) = map[cur];
                    if (line.StartsWith('+')) map[cur] = (a + 1, r);
                    else if (line.StartsWith('-')) map[cur] = (a, r + 1);
                }
            }
        }
        return order.Select(p => new DiffStatEntry(p, map[p].A, map[p].R)).ToList();
    }
}

internal static class ExtraCommands
{
    public static IEnumerable<ISlashCommand> All() =>
        [new UsageCommand(), new BudgetCommand(), new DiffCommand(), new CommitCommand(), new MemoryCommand(), new LearnCommand(), new OutputCommand()];

    private static string N(long n) => n.ToString("N0", CultureInfo.InvariantCulture);

    private sealed class UsageCommand : ISlashCommand
    {
        public string Name => "usage";
        public CommandGroup Group => CommandGroup.Session;
        public string Description => "Show session token usage and cost";
        public Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx)
        {
            var u = ctx.Services.Usage;
            if (u is null) { ctx.Say("Usage tracking is not available.", ctx.Theme.Warning); return Task.CompletedTask; }
            ctx.Say($"Tokens: {N(u.InputTokens)} in · {N(u.OutputTokens)} out · {N(u.TotalTokens)} total ({u.Turns} turns)");
            if (u.SubAgentTokens > 0) ctx.Say($"  of which sub-agents: {N(u.SubAgentTokens)} tokens", ctx.Theme.Dim);
            // Measurement of the endpoint's prompt caching: the application sends a stable prefix, whether it is cached is up to the endpoint.
            if (u.CachedInputTokens > 0) ctx.Say($"Cached input: {N(u.CachedInputTokens)} tokens ({u.CachedInputPercent}% of input)");
            else if (u.NoCacheReported)
                ctx.Say($"Cached input: 0 after {u.ModelCalls} model calls. No cached input tokens reported by the endpoint: prompt caching is probably not active.", ctx.Theme.Warning);
            if (u.Cost is { } cost) ctx.Say($"Cost: {SessionUsage.FormatCost(cost)}");
            else ctx.Say("Cost: set Ass:InputPricePerMillionTokens and Ass:OutputPricePerMillionTokens to see it.", ctx.Theme.Dim);
            if (u.Budget is { } b)
                ctx.Say($"Budget: {N(u.BudgetUsed)} / {N(b)} tokens{(u.Blocked ? " (blocked, use /budget reset)" : "")}", u.OverBudget || u.Blocked ? ctx.Theme.Warning : ctx.Theme.Plain);
            return Task.CompletedTask;
        }
    }

    private sealed class BudgetCommand : ISlashCommand
    {
        public string Name => "budget";
        public CommandGroup Group => CommandGroup.Session;
        public string Description => "Show the session token budget or reset it";
        public string Usage => "/budget [reset]";
        public Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx)
        {
            var u = ctx.Services.Usage;
            if (u is null) { ctx.Say("Usage tracking is not available.", ctx.Theme.Warning); return Task.CompletedTask; }
            if (args.Count > 0)
            {
                if (!args[0].Equals("reset", StringComparison.OrdinalIgnoreCase)) { ctx.Say("Usage: /budget [reset]", ctx.Theme.Warning); return Task.CompletedTask; }
                u.ResetBudget();
                ctx.Say("Budget reset: counting from now.", ctx.Theme.Success);
                return Task.CompletedTask;
            }
            if (u.Budget is not { } b) ctx.Say("No budget set (Ass:SessionTokenBudget).", ctx.Theme.Dim);
            else ctx.Say($"Budget: {N(u.BudgetUsed)} / {N(b)} tokens{(u.Blocked ? " (blocked, use /budget reset)" : "")}");
            return Task.CompletedTask;
        }
    }

    private sealed class DiffCommand : ISlashCommand
    {
        public string Name => "diff";
        public CommandGroup Group => CommandGroup.Changes;
        public string Description => "Show the working tree diff";
        public string Usage => "/diff [staged|full]";
        public async Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx)
        {
            if (ctx.Services.Git is not { } git) { ctx.Say("Git is not available.", ctx.Theme.Warning); return; }
            var staged = args.Any(a => a.Equals("staged", StringComparison.OrdinalIgnoreCase));
            var full = args.Any(a => a.Equals("full", StringComparison.OrdinalIgnoreCase));
            var diff = await git.DiffAsync(staged, ctx.CancellationToken);
            if (diff.IsFailure) { ctx.Say(diff.Error!.Message, ctx.Theme.Error); return; }
            if (string.IsNullOrWhiteSpace(diff.Value)) { ctx.Say(staged ? "No staged changes." : "No changes.", ctx.Theme.Dim); return; }
            new DiffRenderer(ctx.Console, ctx.Theme).Render(diff.Value, full ? null : 200);
        }
    }

    private sealed class CommitCommand : ISlashCommand
    {
        public string Name => "commit";
        public CommandGroup Group => CommandGroup.Changes;
        public string Description => "Show the diff and commit all changes (suggests a Conventional Commits message)";
        public string Usage => "/commit [message]";
        public async Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx)
        {
            if (ctx.Services.Git is not { } git) { ctx.Say("Git is not available.", ctx.Theme.Warning); return; }
            var ct = ctx.CancellationToken;
            var status = await git.StatusAsync(ct);
            if (status.IsFailure) { ctx.Say(status.Error!.Message, ctx.Theme.Error); return; }
            if (status.Value.Entries.Count == 0) { ctx.Say("Nothing to commit.", ctx.Theme.Dim); return; }

            var branch = status.Value.Branch ?? "(detached)";
            ctx.Say($"On {branch}: {status.Value.Entries.Count} changed file(s)", ctx.Theme.Heading);
            foreach (var e in status.Value.Entries.Take(30)) ctx.Say($"  {e.Status,-2} {e.Path}", ctx.Theme.Dim);
            if (status.Value.Entries.Count > 30) ctx.Say($"  {ctx.Theme.Ellipsis} {status.Value.Entries.Count - 30} more", ctx.Theme.Dim);

            // One diff of everything the commit will record for tracked files (staged and unstaged together). Two separate diffs would
            // not run side by side anyway: git calls wait for one gate.
            var diff = await git.DiffAllAsync(ct);
            var combined = diff.IsSuccess ? diff.Value : "";
            var stat = DiffStat.Compute(combined);
            if (stat.Count > 0)
            {
                ctx.Say("Diff stat", ctx.Theme.Heading);
                foreach (var s in stat.Take(30))
                {
                    ctx.Console.Write(new Text($"  {s.Path}  ", ctx.Theme.Plain));
                    ctx.Console.Write(new Text($"+{s.Added}", ctx.Theme.Added));
                    ctx.Console.Write(new Text(" ", ctx.Theme.Plain));
                    ctx.Console.Write(new Text($"-{s.Removed}", ctx.Theme.Removed));
                    ctx.Console.WriteLine();
                }
                if (stat.Count > 30) ctx.Say($"  {ctx.Theme.Ellipsis} {stat.Count - 30} more files", ctx.Theme.Dim);
                ctx.Say($"  {stat.Count} file(s), +{stat.Sum(s => s.Added)} -{stat.Sum(s => s.Removed)} (untracked files are not counted)", ctx.Theme.Dim);
            }

            // the diff itself (tracked changes; untracked files are only listed above)
            if (!string.IsNullOrWhiteSpace(combined))
            {
                ctx.Say("Diff", ctx.Theme.Heading);
                var hidden = new DiffRenderer(ctx.Console, ctx.Theme).Render(combined, 120, fileList: false);   // listed above
                if (hidden > 0) ctx.Say("  run /diff full to see everything", ctx.Theme.Dim);
            }

            var message = string.Join(' ', args).Trim();
            var confirmed = false;
            if (message.Length == 0)
            {
                if (await SuggestAsync(ctx, status.Value, combined, ct) is { } suggestion)
                {
                    ctx.Say("Suggested message", ctx.Theme.Heading);
                    foreach (var line in suggestion.ReplaceLineEndings("\n").Split('\n'))
                    {
                        ctx.Console.Write(new Text("  " + line, ctx.Theme.Accent));
                        ctx.Console.WriteLine();
                    }
                    var choice = await KeyPrompt.ChooseAsync(ctx.Console, ctx.Theme,
                        $"Commit {status.Value.Entries.Count} file(s) (git add -A)?",
                        [('y', "commit with this message"), ('e', "write my own"), ('n', "cancel")], ct);
                    if (choice == 'y') { message = suggestion; confirmed = true; }
                    else if (choice != 'e') { ctx.Say("Not committed.", ctx.Theme.Dim); return; }
                }
                if (!confirmed)
                {
                    if (ctx.Services.Input is not { } input) { ctx.Say("Give a message: /commit <message>.", ctx.Theme.Warning); return; }
                    message = (await input.ReadAsync("message: ", ct) ?? "").Trim();
                    if (message.Length == 0) { ctx.Say("Empty message, nothing committed.", ctx.Theme.Dim); return; }
                }
            }
            if (!ConventionalCommit.IsConventional(message))
                ctx.Say("  Not in Conventional Commits form (type(scope): subject); committing as written if you confirm.", ctx.Theme.Dim);

            if (!confirmed)
            {
                var first = message.ReplaceLineEndings("\n").Split('\n')[0];
                var ok = await KeyPrompt.ConfirmAsync(ctx.Console, ctx.Theme,
                    $"Commit {status.Value.Entries.Count} file(s) (git add -A) with \"{StreamingRenderer.Truncate(first, 80)}\"?", ct);
                if (!ok) { ctx.Say("Not committed.", ctx.Theme.Dim); return; }
            }

            var res = await git.CommitAsync(message, ct);
            if (res.IsFailure) ctx.Say(res.Error!.Message, ctx.Theme.Error);
            else ctx.Say(string.IsNullOrWhiteSpace(res.Value) ? "Committed." : $"Committed: {res.Value.Trim()}", ctx.Theme.Success);
        }
    }

    /// <summary>The model's descriptive message when it answers with a valid Conventional Commits header; null when the user has to write it.</summary>
    private static async Task<string?> SuggestAsync(SlashContext ctx, Ass.Application.Models.GitStatus status, string diff, CancellationToken ct)
    {
        if (ctx.Services.CommitMessages is not { } generator) return null;
        ctx.Say("  Writing a commit message from the diff (the diff, without secret files, goes to the configured model)…", ctx.Theme.Dim);
        var generated = await generator.GenerateAsync(diff, status.Entries, ct);
        if (generated is null) ctx.Say("  The model gave no usable message; write your own.", ctx.Theme.Dim);
        return generated;
    }

    private sealed class MemoryCommand : ISlashCommand
    {
        public string Name => "memory";
        public CommandGroup Group => CommandGroup.Knowledge;
        public string Description => "Show, edit or extend project memory";
        public string Usage => "/memory [edit|add <text>]";
        public async Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx)
        {
            var store = ctx.Services.MemoryStore;
            var sub = args.Count == 0 ? "" : args[0].ToLowerInvariant();
            if (store is null) { ctx.Say("Project memory is not available.", ctx.Theme.Warning); return; }
            var ct = ctx.CancellationToken;
            switch (sub)
            {
                case "":
                    await ShowAsync(ctx, store);
                    break;
                case "add":
                {
                    var text = string.Join(' ', args.Skip(1)).Trim();
                    if (text.Length == 0) { ctx.Say("Usage: /memory add <text>", ctx.Theme.Warning); return; }
                    var r = await store.AppendAsync(text, ct);
                    ctx.Say(r.IsSuccess ? $"Added to {store.MemoryFilePath}." : r.Error!.Message, r.IsSuccess ? ctx.Theme.Success : ctx.Theme.Error);
                    break;
                }
                case "edit":
                {
                    var path = await store.EnsureFileAsync(ct);
                    if (path.IsFailure) { ctx.Say(path.Error!.Message, ctx.Theme.Error); return; }
                    if (ctx.Services.Editor is { } editor && await editor.OpenAsync(path.Value, ct))
                        ctx.Say($"Edited {store.MemoryFilePath}.", ctx.Theme.Dim);
                    else
                        ctx.Say($"No editor ($VISUAL/$EDITOR) available. Edit this file: {path.Value}", ctx.Theme.Warning);
                    break;
                }
                default:
                    ctx.Say("Usage: /memory [edit|add <text>]", ctx.Theme.Warning);
                    break;
            }
        }

        private static async Task ShowAsync(SlashContext ctx, IProjectMemoryStore store)
        {
            var sources = await store.ListSourcesAsync(ctx.CancellationToken);
            var text = ctx.Services.Memory is { } m ? await m.LoadAsync(ctx.CancellationToken) : null;
            ctx.Say($"Memory file: {store.MemoryFilePath}", ctx.Theme.Heading);
            if (string.IsNullOrWhiteSpace(text))
            {
                ctx.Say("Project memory is empty. Use /memory add <text> or /memory edit.", ctx.Theme.Dim);
                return;
            }
            ctx.Say("Loaded from: " + string.Join(", ", sources), ctx.Theme.Dim);
            ctx.Console.WriteLine();
            foreach (var line in text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n')) ctx.Say(line);
        }
    }
}
