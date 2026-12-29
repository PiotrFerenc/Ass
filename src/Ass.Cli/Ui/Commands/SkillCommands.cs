using Ass.Agent.Skills;

namespace Ass.Cli.Ui.Commands;

/// <summary>
/// /skills and /skill: the user's own way to an Agent Skill. Until now only the model could decide to call <c>load_skill</c>.
/// Running a skill starts an ordinary turn whose message tells the model to load that skill and follow it; the skill's text is not
/// read here and <c>load_skill</c> is not bypassed, so mode, approvals, usage and history behave as for a typed prompt.
/// </summary>
internal static class SkillCommands
{
    public const string RunName = "skill";

    public static IEnumerable<ISlashCommand> All() => [new SkillsCommand(), new SkillCommand()];

    /// <summary>A description as one line: front matter may fold it over several.</summary>
    public static string OneLine(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Hands the turn to the chat loop. The name in the prompt is the catalog's, the request is the user's text untouched.</summary>
    public static void Run(SlashContext ctx, SkillInfo skill, string request)
    {
        ctx.Say($"Running skill {skill.Name} ({Origin(skill)}).", ctx.Theme.Dim);
        ctx.RunPrompt(SkillInvocation.BuildPrompt(skill, request));
    }

    private static string Origin(SkillInfo skill) => skill.Origin == SkillOrigin.User ? "user" : "project";

    private static string Places(SkillCatalogSnapshot s) =>
        $"Skills live in {s.UserDirectory ?? "(no user directory)"} (user) and {s.ProjectDirectory ?? "<solution>/.ass/skills"} (project, loaded after a one-time trust prompt). " +
        "Each is a directory with a SKILL.md whose front matter has a name (equal to the directory name) and a description. " +
        "A skills directory created after start, or a project set that was declined, needs a restart.";

    /// <summary>Why project skills are missing, when they exist but were not loaded.</summary>
    private static string? ProjectNote(SkillCatalogSnapshot s) => s.ProjectStatus switch
    {
        ProjectSkillsStatus.Declined => $"Project skills in {s.ProjectDirectory} were not loaded: the set is not trusted. Restart Ass to be asked again.",
        ProjectSkillsStatus.RejectedOutsideRoot => $"Project skills in {s.ProjectDirectory} were rejected: the directory, or a link in it, leads outside the solution directory.",
        _ => null,
    };

    private sealed class SkillsCommand : ISlashCommand
    {
        public string Name => "skills";
        public CommandGroup Group => CommandGroup.Knowledge;
        public string Description => "List the skills you can run";
        public async Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx)
        {
            if (ctx.Registry.Skills is not { } catalog) { ctx.Say("Skills are not available.", ctx.Theme.Warning); return; }
            var snapshot = await catalog.RefreshAsync(ctx.CancellationToken);
            if (snapshot.Skills.Count == 0) ctx.Say("No skills available.", ctx.Theme.Dim);
            else
            {
                ctx.Say($"Skills ({snapshot.Skills.Count})", ctx.Theme.Heading);
                var nameWidth = snapshot.Skills.Max(s => s.Name.Length);
                var lineWidth = Math.Max(40, ctx.Console.Profile.Width - 1);
                foreach (var skill in snapshot.Skills.OrderBy(s => s.Name, StringComparer.Ordinal))
                {
                    // a command of the same name wins the short form; say how this one is reached
                    var hidden = ctx.Registry.TryGet(skill.Name, out _) ? $"[run with /{RunName} {skill.Name}] " : "";
                    ctx.Say(StreamingRenderer.Truncate($"  {skill.Name.PadRight(nameWidth)}  {Origin(skill),-7}  {hidden}{OneLine(skill.Description)}", lineWidth));
                }
                ctx.Say($"Run one with /<name> [request] or /{RunName} <name> [request].", ctx.Theme.Dim);
            }
            if (snapshot.Problem is { } problem) ctx.Say(problem, ctx.Theme.Warning);
            if (ProjectNote(snapshot) is { } note) ctx.Say(note, ctx.Theme.Warning);
            ctx.Say(Places(snapshot), ctx.Theme.Dim);
        }
    }

    private sealed class SkillCommand : ISlashCommand
    {
        public string Name => RunName;
        public CommandGroup Group => CommandGroup.Knowledge;
        public string Description => "Run a skill: the agent loads it and applies it to your request";
        public string Usage => $"/{RunName} <name> [request]";
        public async Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx)
        {
            if (ctx.Registry.Skills is not { } catalog) { ctx.Say("Skills are not available.", ctx.Theme.Warning); return; }
            // The raw line, not the tokens: the request goes to the model with its quotes and spacing.
            var (name, request) = SlashCommandParser.SplitFirst(ctx.RawArguments);
            if (name.Length == 0) { ctx.Say($"Usage: {Usage}. /skills lists them.", ctx.Theme.Warning); return; }
            var snapshot = await catalog.RefreshAsync(ctx.CancellationToken);
            if (snapshot.Find(name) is not { } skill)
            {
                ctx.Say($"Unknown skill '{name}'. /skills lists the available ones.", ctx.Theme.Warning);
                if (ProjectNote(snapshot) is { } note) ctx.Say(note, ctx.Theme.Dim);
                return;
            }
            Run(ctx, skill, request);
        }
    }
}
