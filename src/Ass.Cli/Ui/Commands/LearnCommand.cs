using Ass.Application.Models;
using Ass.Cli.Adapters;
using Spectre.Console;

namespace Ass.Cli.Ui.Commands;

/// <summary>
/// /learn: reflects on the current session (journal + working-tree diff) and proposes lessons; the user approves, edits or skips each one
/// before anything is written to .ass/lessons. Also: list, show &lt;id&gt;, forget &lt;id&gt;.
/// </summary>
internal sealed class LearnCommand : ISlashCommand
{
    public string Name => "learn";
    public CommandGroup Group => CommandGroup.Knowledge;
    public string Description => "Learn from this session: propose lessons for future planning, or list/forget them";
    public string Usage => "/learn [list|show <id>|forget <id>|prune|share <id>]";

    public async Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx)
    {
        if (ctx.Services.Lessons is not { } store) { ctx.Say("Lessons are not available.", ctx.Theme.Warning); return; }
        var sub = args.Count == 0 ? "" : args[0].ToLowerInvariant();
        var ct = ctx.CancellationToken;
        switch (sub)
        {
            case "":
                await ReflectAsync(ctx, store);
                break;
            case "list":
            {
                var all = await store.ListAsync(includeRetired: false, ct);
                if (all.Count == 0) { ctx.Say($"No lessons yet ({store.DirectoryPath}). Run /learn after a piece of work.", ctx.Theme.Dim); return; }
                ctx.Say($"{all.Count} lesson(s) in {store.DirectoryPath}", ctx.Theme.Heading);
                foreach (var l in all)
                    ctx.Say($"  {l.Id}  [{Kind(l)}]{(l.Shared ? " [shared]" : "")} {l.Title}  (confirmed {l.Confirmations}×, recalled {l.Hits}×, helped {l.Helped}×, misled {l.Misled}×)", ctx.Theme.Plain);
                if (ctx.Services.LessonHealth is { } health && (await health.FindStaleAsync(ct)).Count is > 0 and var n)
                    ctx.Say($"  {n} lesson(s) look stale: run /learn prune to review them.", ctx.Theme.Warning);
                break;
            }
            case "prune":
                await PruneAsync(ctx, store);
                break;
            case "show" when args.Count > 1:
            {
                var l = await store.GetAsync(args[1], ct);
                if (l is null) { ctx.Say($"No lesson '{args[1]}'.", ctx.Theme.Warning); return; }
                Show(ctx, l.Title, l.Kind, l.Situation, l.Rule, l.Evidence, l.Tags, l.Paths);
                if (l.Retired) ctx.Say("  (retired)", ctx.Theme.Dim);
                if (l.Shared) ctx.Say("  (shared: read-only; /learn forget retires it for this repository only)", ctx.Theme.Dim);
                break;
            }
            case "forget" when args.Count > 1:
            {
                var r = await store.RetireAsync(args[1], ct);
                ctx.Say(r.IsSuccess ? $"Retired '{args[1]}': it will not be recalled any more (the file stays in {store.DirectoryPath})." : r.Error!.Message,
                    r.IsSuccess ? ctx.Theme.Success : ctx.Theme.Warning);
                break;
            }
            case "share" when args.Count > 1:
                await ShareAsync(ctx, store, args[1]);
                break;
            default:
                ctx.Say("Usage: " + Usage, ctx.Theme.Warning);
                break;
        }
    }

    private static async Task ReflectAsync(SlashContext ctx, Application.Abstractions.ILessonStore store)
    {
        var ct = ctx.CancellationToken;
        if (ctx.Services.Learner is not { } learner || ctx.Services.Journal is not { } journal) { ctx.Say("Learning is not available.", ctx.Theme.Warning); return; }
        if (!ctx.Console.Profile.Capabilities.Interactive) { ctx.Say("/learn needs an interactive console: every lesson has to be approved.", ctx.Theme.Warning); return; }
        if (!journal.HasContent)
        {
            ctx.Say("Nothing to learn from yet: no turn has been recorded in this session (a session restored with /resume is not recorded).", ctx.Theme.Dim);
            return;
        }

        string? diff = null;
        if (ctx.Services.Git is { } git && await git.DiffAsync(false, ct) is { IsSuccess: true } d && !string.IsNullOrWhiteSpace(d.Value)) diff = d.Value;

        ctx.Say("  Reflecting on this session (the journal and the uncommitted diff, without secret files, go to the configured model)…", ctx.Theme.Dim);
        var existing = await store.ListAsync(includeRetired: false, ct);
        // The recalled lessons are normally among the ones just listed; only an id that is not there is looked up on its own.
        var byId = new Dictionary<string, Lesson>(StringComparer.Ordinal);
        foreach (var l in existing) byId.TryAdd(l.Id, l);
        var recalled = new List<Lesson>();
        foreach (var id in journal.RecalledLessonIds)
        {
            if (byId.TryGetValue(id, out var listed) && !listed.Retired) recalled.Add(listed);
            else if (await store.GetAsync(id, ct) is { Retired: false } l) recalled.Add(l);
        }
        var result = await learner.ProposeAsync(journal.Render(), diff, existing, recalled, ct);
        if (result.IsFailure) { ctx.Say(result.Error!.Message, ctx.Theme.Error); return; }
        journal.MarkLearned();   // these events are now accounted for; no more /learn hints for them
        var proposed = result.Value;

        await RateAsync(ctx, store, recalled, proposed.Ratings);
        if (proposed.Drafts.Count == 0) { ctx.Say("No new lesson worth keeping from this session.", ctx.Theme.Dim); return; }

        ctx.Say($"{proposed.Drafts.Count} proposed lesson(s). Nothing is saved until you approve it.", ctx.Theme.Heading);
        int saved = 0, i = 0;
        foreach (var draft0 in proposed.Drafts)
        {
            var draft = draft0;
            i++;
            ctx.Say($"Lesson {i}/{proposed.Drafts.Count}", ctx.Theme.Heading);
            Show(ctx, draft.Title, draft.Kind, draft.Situation, draft.Rule, draft.Evidence, draft.Tags, draft.Paths);
            var choice = await KeyPrompt.ChooseAsync(ctx.Console, ctx.Theme, "Save this lesson?", [('y', "save"), ('e', "edit the rule"), ('n', "skip"), ('q', "stop")], ct);
            if (choice == 'q' || choice is null) break;
            if (choice == 'n') continue;
            if (choice == 'e')
            {
                if (ctx.Services.Input is not { } input) { ctx.Say("Cannot edit here; skipped.", ctx.Theme.Warning); continue; }
                var edited = (await input.ReadAsync("rule: ", ct) ?? "").Trim();
                if (edited.Length == 0) { ctx.Say("Empty rule, skipped.", ctx.Theme.Dim); continue; }
                draft = draft with { Rule = edited };
            }
            var r = await store.SaveAsync(draft, ct);
            if (r.IsFailure) { ctx.Say(r.Error!.Message, ctx.Theme.Error); continue; }
            saved++;
            ctx.Say(r.Value.Merged
                ? $"  merged into '{r.Value.Lesson.Id}' (now confirmed {r.Value.Lesson.Confirmations}×)"
                : $"  saved as '{r.Value.Lesson.Id}'", ctx.Theme.Success);
        }
        ctx.Say(saved == 0 ? "Nothing saved." : $"{saved} lesson(s) in {store.DirectoryPath}; they are recalled when you plan a related task. Commit the folder to share them.", ctx.Theme.Dim);
    }

    /// <summary>Shows the verdicts on the lessons recalled in this session; applied (and misleading ones offered for retirement) only after the user agrees.</summary>
    private static async Task RateAsync(SlashContext ctx, Application.Abstractions.ILessonStore store, IReadOnlyList<Lesson> recalled, IReadOnlyList<LessonRating> ratings)
    {
        var ct = ctx.CancellationToken;
        var titles = recalled.ToDictionary(l => l.Id, l => l.Title, StringComparer.Ordinal);
        var valid = ratings.Where(r => titles.ContainsKey(r.LessonId)).ToList();
        if (valid.Count == 0) return;
        ctx.Say("Lessons recalled in this session", ctx.Theme.Heading);
        foreach (var r in valid)
            ctx.Say($"  {(r.Verdict == LessonVerdict.Helped ? "helped" : "misled")}  {r.LessonId}: {titles[r.LessonId]}{(r.Note is null ? "" : " — " + r.Note)}", r.Verdict == LessonVerdict.Helped ? ctx.Theme.Success : ctx.Theme.Warning);
        if (!await KeyPrompt.ConfirmAsync(ctx.Console, ctx.Theme, "Record these verdicts?", ct)) return;
        foreach (var r in valid)
        {
            var updated = await store.RateAsync(r.LessonId, r.Verdict, ct);
            if (updated.IsFailure) { ctx.Say(updated.Error!.Message, ctx.Theme.Error); continue; }
            var l = updated.Value;
            if (l.Misled >= 2 && l.Misled > l.Helped
                && await KeyPrompt.ConfirmAsync(ctx.Console, ctx.Theme, $"'{l.Id}' misled the agent {l.Misled}× (helped {l.Helped}×). Retire it?", ct))
                ctx.Say((await store.RetireAsync(l.Id, ct)).IsSuccess ? $"  retired '{l.Id}'" : "  could not retire it", ctx.Theme.Dim);
        }
    }

    /// <summary>/learn share &lt;id&gt;: copies one local lesson, scrubbed and without workspace paths, to Ass:SharedLessonsPath after the user has seen exactly what is copied.</summary>
    private static async Task ShareAsync(SlashContext ctx, Application.Abstractions.ILessonStore store, string id)
    {
        var ct = ctx.CancellationToken;
        if (ctx.Services.SharedLessons is not { IsConfigured: true } shared) { ctx.Say("No shared lessons directory: set Ass:SharedLessonsPath in appsettings.json.", ctx.Theme.Warning); return; }
        if (!ctx.Console.Profile.Capabilities.Interactive) { ctx.Say("/learn share needs an interactive console: the copy has to be confirmed.", ctx.Theme.Warning); return; }
        var l = await store.GetAsync(id, ct);
        if (l is null) { ctx.Say($"No lesson '{id}'.", ctx.Theme.Warning); return; }
        if (l.Shared) { ctx.Say($"'{id}' already comes from the shared directory.", ctx.Theme.Warning); return; }
        if (l.Retired) { ctx.Say($"'{id}' is retired; there is nothing to share.", ctx.Theme.Warning); return; }

        string S(string? t) => ModelLessonLearner.ScrubText(t ?? "", ctx.Services.Secrets);
        var copy = l with
        {
            Title = S(l.Title), Situation = S(l.Situation), Rule = S(l.Rule), Evidence = l.Evidence is null ? null : S(l.Evidence),
            Tags = l.Tags.Select(S).ToList(), Paths = l.Paths,
            LastUsed = null, Hits = 0, Helped = 0, Misled = 0, Confirmations = 1, Retired = false, Shared = true,
        };
        if (copy.Paths.Count > 0)
        {
            ctx.Say($"  This lesson names workspace paths: {string.Join(", ", copy.Paths)}", ctx.Theme.Warning);
            if (await KeyPrompt.ConfirmAsync(ctx.Console, ctx.Theme, "Strip the paths from the shared copy (they only make sense in this repository)?", ct)) copy = copy with { Paths = [] };
        }
        var scrubbed = copy.Title != l.Title || copy.Situation != l.Situation || copy.Rule != l.Rule || copy.Evidence != l.Evidence || !copy.Tags.SequenceEqual(l.Tags);
        ctx.Say($"Copy to {shared.SharedDirectory}{Path.DirectorySeparatorChar}{l.Id}.md (scope: shared), counters reset:", ctx.Theme.Heading);
        Show(ctx, copy.Title, copy.Kind, copy.Situation, copy.Rule, copy.Evidence, copy.Tags, copy.Paths);
        if (scrubbed) ctx.Say("  (secret-like text was replaced by ***)", ctx.Theme.Warning);
        if (!await KeyPrompt.ConfirmAsync(ctx.Console, ctx.Theme, "Copy this lesson to the shared directory?", ct)) { ctx.Say("Not shared.", ctx.Theme.Dim); return; }

        var overwrite = false;
        if (await shared.ExistsAsync(l.Id, ct))
        {
            if (!await KeyPrompt.ConfirmAsync(ctx.Console, ctx.Theme, $"A shared lesson '{l.Id}' already exists. Overwrite it?", ct)) { ctx.Say("Not shared.", ctx.Theme.Dim); return; }
            overwrite = true;
        }
        var r = await shared.PublishAsync(copy, overwrite, ct);
        ctx.Say(r.IsSuccess ? $"Shared '{l.Id}'. Other repositories that set the same Ass:SharedLessonsPath will recall it ([shared]); your local lesson is unchanged." : r.Error!.Message,
            r.IsSuccess ? ctx.Theme.Success : ctx.Theme.Error);
    }

    /// <summary>/learn prune: walks the lessons that look stale and retires the ones the user confirms.</summary>
    private static async Task PruneAsync(SlashContext ctx, Application.Abstractions.ILessonStore store)
    {
        var ct = ctx.CancellationToken;
        if (ctx.Services.LessonHealth is not { } health) { ctx.Say("Lesson health checks are not available.", ctx.Theme.Warning); return; }
        var stale = await health.FindStaleAsync(ct);
        if (stale.Count == 0) { ctx.Say("All lessons look healthy.", ctx.Theme.Dim); return; }
        if (!ctx.Console.Profile.Capabilities.Interactive) { ctx.Say("/learn prune needs an interactive console: every retirement has to be confirmed.", ctx.Theme.Warning); return; }
        ctx.Say($"{stale.Count} lesson(s) look stale. Retired lessons stay on disk but are never recalled.", ctx.Theme.Heading);
        var retired = 0;
        foreach (var s in stale)
        {
            Show(ctx, s.Lesson.Title, s.Lesson.Kind, s.Lesson.Situation, s.Lesson.Rule, s.Lesson.Evidence, s.Lesson.Tags, s.Lesson.Paths);
            foreach (var reason in s.Reasons) ctx.Say($"  stale:    {reason}", ctx.Theme.Warning);
            var choice = await KeyPrompt.ChooseAsync(ctx.Console, ctx.Theme, $"Retire '{s.Lesson.Id}'?", [('y', "retire"), ('n', "keep"), ('q', "stop")], ct);
            if (choice == 'q' || choice is null) break;
            if (choice == 'y' && (await store.RetireAsync(s.Lesson.Id, ct)).IsSuccess) retired++;
        }
        ctx.Say(retired == 0 ? "Nothing retired." : $"Retired {retired} lesson(s).", ctx.Theme.Dim);
    }

    private static string Kind(Lesson l) => l.Kind == LessonKind.Antipattern ? "antipattern" : "practice";

    private static void Show(SlashContext ctx, string title, LessonKind kind, string situation, string rule, string? evidence, IReadOnlyList<string> tags, IReadOnlyList<string> paths)
    {
        ctx.Say($"  {(kind == LessonKind.Antipattern ? "antipattern" : "practice")}: {title}", ctx.Theme.Accent);
        if (situation.Length > 0) ctx.Say($"  when:     {situation}", ctx.Theme.Plain);
        ctx.Say($"  rule:     {rule}", ctx.Theme.Plain);
        if (!string.IsNullOrWhiteSpace(evidence)) ctx.Say($"  evidence: {evidence}", ctx.Theme.Dim);
        if (tags.Count > 0) ctx.Say($"  tags:     {string.Join(", ", tags)}", ctx.Theme.Dim);
        if (paths.Count > 0) ctx.Say($"  paths:    {string.Join(", ", paths)}", ctx.Theme.Dim);
    }
}
