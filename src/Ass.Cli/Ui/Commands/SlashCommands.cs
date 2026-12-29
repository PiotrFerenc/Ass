using Ass.Application.Models;
using Spectre.Console;

namespace Ass.Cli.Ui.Commands;

public interface ISessionCatalog
{
    Task<IReadOnlyList<SessionSummary>> ListAsync(CancellationToken ct);
}

public interface IUndoAction
{
    Task<UndoResult> UndoAsync(CancellationToken ct);
}

/// <summary>State/operations of the running chat session that slash commands need.</summary>
public interface ISessionControl
{
    AgentMode Mode { get; }
    string Model { get; }
    IReadOnlyList<TodoItem> Todos { get; }
    Task SetModeAsync(AgentMode mode, CancellationToken ct);
    Task<ModelChangeResult> SetModelAsync(string model, CancellationToken ct);
    Task ClearAsync(CancellationToken ct);
    /// <summary>Summarises the conversation into a fresh session (old one stays saved); returns the message to show, also on failure.</summary>
    Task<string> CompactAsync(CancellationToken ct);
    Task<bool> ResumeAsync(string sessionId, CancellationToken ct);
    /// <summary>The last requests of the current session with their answers, oldest first.</summary>
    IReadOnlyList<Agent.Runtime.ConversationExchange> RecentExchanges(int count) => [];
}

public sealed class SlashContext
{
    public SlashContext(IAnsiConsole console, Theme theme, ISessionControl session, ISessionCatalog sessions, IUndoAction undo, SlashCommandRegistry registry, CancellationToken ct = default, SlashServices? services = null)
    {
        Console = console; Theme = theme; Session = session; Sessions = sessions; Undo = undo; Registry = registry; CancellationToken = ct;
        Services = services ?? new SlashServices();
    }

    public IAnsiConsole Console { get; }
    public Theme Theme { get; }
    public ISessionControl Session { get; }
    public ISessionCatalog Sessions { get; }
    public IUndoAction Undo { get; }
    public SlashCommandRegistry Registry { get; }
    public CancellationToken CancellationToken { get; }
    public SlashServices Services { get; }
    public bool ExitRequested { get; private set; }
    public void RequestExit() => ExitRequested = true;

    /// <summary>
    /// Everything the user typed after the command name, as typed (quotes and spacing kept, outer whitespace trimmed). For commands
    /// that pass text on; the tokens given to <see cref="ISlashCommand.ExecuteAsync"/> have lost both.
    /// </summary>
    public string RawArguments { get; internal set; } = "";

    /// <summary>Set by a command that wants the chat loop to run a turn with this prompt as soon as the command returns.</summary>
    public string? PromptToRun { get; private set; }
    public void RunPrompt(string prompt) => PromptToRun = prompt;

    public void Say(string text, Style? style = null)
    {
        Console.Write(new Text(text, style ?? Theme.Plain));
        Console.WriteLine();
    }
}

/// <summary>Sections of /help, in the order they are shown.</summary>
public enum CommandGroup { Session, ModelAndMode, Changes, Knowledge, Other }

public interface ISlashCommand
{
    string Name { get; }
    string Description { get; }
    string Usage => "/" + Name;
    CommandGroup Group => CommandGroup.Other;
    Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx);
}

/// <param name="RawArgs">The line after the command name, as typed (see <see cref="SlashContext.RawArguments"/>).</param>
public sealed record SlashInvocation(string Name, IReadOnlyList<string> Args, string RawArgs = "");

public static class SlashCommandParser
{
    /// <summary>Returns null when the line is not a slash command. "//" or "/path/..." style input is not treated as a command.</summary>
    public static SlashInvocation? Parse(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        var t = line.Trim();
        if (t.Length < 2 || t[0] != '/' || char.IsWhiteSpace(t[1]) || t[1] == '/') return null;
        var tokens = Tokenize(t[1..]);
        if (tokens.Count == 0) return null;
        var name = tokens[0];
        if (name.Contains('/')) return null;
        return new SlashInvocation(name.ToLowerInvariant(), tokens.Skip(1).ToList(), SplitFirst(t[1..]).Remainder);
    }

    /// <summary>
    /// The first whitespace-delimited word and the untouched text after it (leading whitespace of the rest removed). Unlike
    /// <see cref="Tokenize"/> nothing is unquoted or re-joined, so a request passed on to the model keeps its quotes and spacing.
    /// </summary>
    public static (string First, string Remainder) SplitFirst(string s)
    {
        s = s.TrimStart();
        var end = 0;
        while (end < s.Length && !char.IsWhiteSpace(s[end])) end++;
        return (s[..end], s[end..].TrimStart());
    }

    public static List<string> Tokenize(string s)
    {
        var res = new List<string>();
        var cur = new System.Text.StringBuilder();
        char? quote = null;
        var has = false;
        foreach (var c in s)
        {
            if (quote is { } q)
            {
                if (c == q) quote = null; else cur.Append(c);
            }
            else if (c is '"' or '\'') { quote = c; has = true; }
            else if (char.IsWhiteSpace(c))
            {
                if (cur.Length > 0 || has) { res.Add(cur.ToString()); cur.Clear(); has = false; }
            }
            else cur.Append(c);
        }
        if (cur.Length > 0 || has) res.Add(cur.ToString());
        return res;
    }
}

public sealed class SlashCommandRegistry
{
    private readonly Dictionary<string, ISlashCommand> _commands = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<ISlashCommand> Commands => _commands.Values.OrderBy(c => c.Name, StringComparer.Ordinal);

    /// <summary>
    /// The skills the agent can load. With it, "/name" runs the skill of that name when no command has it, and completion offers the
    /// skills after the commands. Null (the default) leaves the registry with commands only.
    /// </summary>
    public Agent.Skills.ISkillCatalog? Skills { get; set; }

    public SlashCommandRegistry Register(ISlashCommand command)
    {
        _commands[command.Name] = command;
        return this;
    }

    public bool TryGet(string name, out ISlashCommand command) => _commands.TryGetValue(name, out command!);

    /// <summary>
    /// Tab-completion candidates; each result is the full line, with a trailing space. For a partially typed "/name": the commands,
    /// then the skills that no command hides (marked as skills). For "/skill name": the skill names. The skills come from the last
    /// list read (no file access here: this runs on every keystroke).
    /// </summary>
    public IReadOnlyList<CompletionItem> Complete(string text)
    {
        if (text.Length == 0 || text[0] != '/') return [];
        var skills = (Skills?.Current.Skills ?? []).OrderBy(s => s.Name, StringComparer.Ordinal);
        if (text.Any(char.IsWhiteSpace))
        {
            var (first, rest) = SlashCommandParser.SplitFirst(text[1..]);
            if (rest.Any(char.IsWhiteSpace)) return [];
            if (!first.Equals(SkillCommands.RunName, StringComparison.OrdinalIgnoreCase)) return [];
            return skills
                .Where(s => s.Name.StartsWith(rest, StringComparison.OrdinalIgnoreCase))
                .Select(s => new CompletionItem($"/{SkillCommands.RunName} {s.Name} ", SkillCommands.OneLine(s.Description)))
                .ToList();
        }
        var prefix = text[1..];
        return
        [
            .. _commands.Keys
                .Where(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.Ordinal)
                .Select(n => new CompletionItem("/" + n + " ", _commands[n].Description)),
            .. skills
                .Where(s => !_commands.ContainsKey(s.Name) && s.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Select(s => new CompletionItem("/" + s.Name + " ", "skill: " + SkillCommands.OneLine(s.Description))),
        ];
    }

    public string? ClosestMatch(string name)
    {
        string? best = null;
        var bestDist = int.MaxValue;
        // skills can be typed as "/name" too, so a mistyped one is suggested like a command
        foreach (var c in _commands.Keys.Concat(Skills?.Current.Skills.Select(s => s.Name) ?? []))
        {
            var d = Levenshtein(name, c);
            if (c.StartsWith(name, StringComparison.OrdinalIgnoreCase)) d = 0;
            if (d < bestDist) { bestDist = d; best = c; }
        }
        return bestDist <= Math.Max(2, name.Length / 2) ? best : null;
    }

    /// <summary>Executes a slash line. Returns false when the line is not a slash command.</summary>
    public async Task<bool> TryExecuteAsync(string line, SlashContext ctx)
    {
        var inv = SlashCommandParser.Parse(line);
        if (inv is null) return false;
        ctx.RawArguments = inv.RawArgs;
        if (!TryGet(inv.Name, out var cmd))
        {
            // Short form: "/name request" runs the skill of that name. Commands were looked up first, so they always win.
            if (Skills is { } catalog)
            {
                try
                {
                    var available = await catalog.RefreshAsync(ctx.CancellationToken);
                    if (available.Find(inv.Name) is { } skill) { SkillCommands.Run(ctx, skill, inv.RawArgs); return true; }
                }
                catch (OperationCanceledException)
                {
                    ctx.Say("Cancelled.", ctx.Theme.Dim);
                    return true;
                }
            }
            var hint = ClosestMatch(inv.Name);
            ctx.Say($"Unknown command /{inv.Name}." + (hint is null ? " Type /help for a list." : $" Did you mean /{hint}?"), ctx.Theme.Warning);
            return true;
        }
        try
        {
            await cmd.ExecuteAsync(inv.Args, ctx);
        }
        catch (OperationCanceledException)
        {
            ctx.Say("Cancelled.", ctx.Theme.Dim);
        }
        return true;
    }

    public static SlashCommandRegistry CreateDefault()
    {
        var r = new SlashCommandRegistry();
        foreach (var c in BuiltInCommands.All(r)) r.Register(c);
        return r;
    }

    internal static int Levenshtein(string a, string b)
    {
        a = a.ToLowerInvariant(); b = b.ToLowerInvariant();
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
            for (var j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }
}

public static class BuiltInCommands
{
    public static IEnumerable<ISlashCommand> All(SlashCommandRegistry registry) =>
    [
        new HelpCommand(registry), new ExitCommand(), new ClearCommand(), new TodosCommand(), new ModeCommand(),
        new ResumeCommand(), new ModelCommand(), new CompactCommand(), new UndoCommand(), new ThemeCommand(),
        .. ExtraCommands.All(),
        .. SkillCommands.All(),
    ];

    private sealed class HelpCommand(SlashCommandRegistry registry) : ISlashCommand
    {
        public string Name => "help";
        public string Description => "List available commands";
        public Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx)
        {
            foreach (var group in registry.Commands.GroupBy(c => c.Group).OrderBy(g => g.Key))
                Section(ctx, Title(group.Key), group.Select(c => (c.Usage, c.Description)));
            Section(ctx, "Keyboard shortcuts", Shortcuts);
            return Task.CompletedTask;
        }

        private static readonly (string, string)[] Shortcuts =
        [
            ("Shift+Tab", "Switch between plan and execute mode"),
            ("Tab", "Complete the command or skill"),
            ("@", "Complete a file path"),
            ("Up / Down", "Go through the history"),
            ("Ctrl+R", "Search the history"),
            ("Ctrl+A / Ctrl+E", "Go to the start / end of the line"),
            ("Ctrl+Left / Ctrl+Right", "Move by word"),
            ("Ctrl+W / Ctrl+K / Ctrl+U", "Delete the word / to the end / the line"),
            ("Shift+Enter or trailing \\", "Start a new line"),
            ("Esc", "Cancel the turn"),
            ("Enter during a turn", "Queue the typed text as the next message"),
            ("Ctrl+C", "Cancel the turn; twice to exit"),
            ("Ctrl+D", "Exit"),
        ];

        private static string Title(CommandGroup group) => group switch
        {
            CommandGroup.Session => "Session",
            CommandGroup.ModelAndMode => "Model and mode",
            CommandGroup.Changes => "Changes and git",
            CommandGroup.Knowledge => "Knowledge and skills",
            _ => "Other",
        };

        /// <summary>Two columns; an entry too long for the first one gets a line of its own, and descriptions wrap within the second.</summary>
        private static void Section(SlashContext ctx, string title, IEnumerable<(string Left, string Right)> entries)
        {
            const int left = 26;
            ctx.Say(title, ctx.Theme.Heading);
            var width = Math.Max(20, ctx.Console.Profile.Width - left - 4);
            foreach (var (name, text) in entries)
            {
                var first = name;
                if (name.Length > left) { ctx.Say("  " + name); first = ""; }
                foreach (var row in Band.Wrap(text, width))
                {
                    ctx.Say($"  {first.PadRight(left)} {row}");
                    first = "";
                }
            }
            ctx.Console.WriteLine();
        }
    }

    private sealed class ExitCommand : ISlashCommand
    {
        public string Name => "exit";
        public CommandGroup Group => CommandGroup.Session;
        public string Description => "Exit the application";
        public Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx) { ctx.RequestExit(); return Task.CompletedTask; }
    }

    private sealed class ClearCommand : ISlashCommand
    {
        public string Name => "clear";
        public CommandGroup Group => CommandGroup.Session;
        public string Description => "Clear the screen and start a fresh conversation context";
        public async Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx)
        {
            await ctx.Session.ClearAsync(ctx.CancellationToken);
            if (ctx.Console.Profile.Capabilities.Interactive) ctx.Console.Clear();
            ctx.Say("Context cleared.", ctx.Theme.Dim);
        }
    }

    private sealed class TodosCommand : ISlashCommand
    {
        public string Name => "todos";
        public CommandGroup Group => CommandGroup.Session;
        public string Description => "Show the current plan / todo list";
        public Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx)
        {
            new StreamingRenderer(ctx.Console, ctx.Theme).RenderTodos(ctx.Session.Todos);
            return Task.CompletedTask;
        }
    }

    private sealed class ModeCommand : ISlashCommand
    {
        public string Name => "mode";
        public CommandGroup Group => CommandGroup.ModelAndMode;
        public string Description => "Show or switch mode (plan|execute)";
        public string Usage => "/mode [plan|execute]";
        public async Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx)
        {
            var r = new StreamingRenderer(ctx.Console, ctx.Theme);
            if (args.Count == 0) { r.RenderMode(ctx.Session.Mode); return; }
            if (!Enum.TryParse<AgentMode>(args[0], ignoreCase: true, out var mode) || !Enum.IsDefined(mode))
            {
                ctx.Say($"Unknown mode '{args[0]}'. Use plan or execute.", ctx.Theme.Warning);
                return;
            }
            await ctx.Session.SetModeAsync(mode, ctx.CancellationToken);
            r.RenderMode(mode);
        }
    }

    internal static string RelativeTime(DateTimeOffset then, DateTimeOffset now) => (now - then) switch
    {
        { TotalMinutes: < 1 } => "just now",   // also a clock that was set back
        { TotalHours: < 1 } d => $"{(int)d.TotalMinutes} min ago",
        { TotalDays: < 1 } d => $"{(int)d.TotalHours} h ago",
        { TotalDays: < 2 } => "1 day ago",
        { TotalDays: < 14 } d => $"{(int)d.TotalDays} days ago",
        _ => then.LocalDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
    };

    private sealed class ResumeCommand : ISlashCommand
    {
        public string Name => "resume";
        public CommandGroup Group => CommandGroup.Session;
        public string Description => "Resume a previous session (pick from a list or give an id)";
        public string Usage => "/resume [id]";
        public async Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx)
        {
            string id;
            if (args.Count > 0) id = args[0];
            else
            {
                var list = await ctx.Sessions.ListAsync(ctx.CancellationToken);
                if (list.Count == 0) { ctx.Say("No saved sessions.", ctx.Theme.Dim); return; }
                if (!ctx.Console.Profile.Capabilities.Interactive)
                {
                    ctx.Say("Non-interactive console: use /resume <id>.", ctx.Theme.Warning);
                    foreach (var s in list) ctx.Say($"  {s.Id}  {s.Title}");
                    return;
                }
                var now = DateTimeOffset.UtcNow;
                var room = Math.Max(20, ctx.Console.Profile.Width - 4);   // one row per session: the list marks the selected one in front
                var picked = await new SelectionPrompt<SessionSummary>()
                    .Title("Select a session to resume (Esc cancels)")
                    .PageSize(12)
                    .EnableSearch()
                    .SearchPlaceholderText("(type to search)")
                    .HighlightStyle(ctx.Theme.Accent)
                    .UseConverter(s => Band.Fit($"{RelativeTime(s.LastUsed, now),-12}  {SkillCommands.OneLine(s.Title)}", room, ctx.Theme.Ellipsis).EscapeMarkup())
                    .AddChoices(list.OrderByDescending(s => s.LastUsed))
                    .AddCancelResult(() => null!)
                    .ShowAsync(ctx.Console, ctx.CancellationToken);
                if (picked is null) { ctx.Say("Cancelled.", ctx.Theme.Dim); return; }
                id = picked.Id;
            }
            var ok = await ctx.Session.ResumeAsync(id, ctx.CancellationToken);
            ctx.Say(ok ? $"Resumed session {id}." : $"Could not resume session {id}.", ok ? ctx.Theme.Success : ctx.Theme.Error);
            if (ok) ShowRecent(ctx);
        }

        /// <summary>Where the conversation stopped: the last exchanges, each side cut to a few lines.</summary>
        private static void ShowRecent(SlashContext ctx)
        {
            foreach (var (request, answer) in ctx.Session.RecentExchanges(2))
            {
                ctx.Console.WriteLine();
                ctx.Say(ctx.Theme.Prompt + Shorten(request, 6, 500, ctx.Theme.Ellipsis), ctx.Theme.Dim);
                if (answer is null) continue;
                ctx.Console.WriteLine();
                var renderer = new StreamingRenderer(ctx.Console, ctx.Theme);
                renderer.Append(Shorten(answer, 24, 2000, ctx.Theme.Ellipsis));
                renderer.Complete();
            }
        }

        private static string Shorten(string text, int maxLines, int maxChars, string ellipsis)
        {
            var lines = text.ReplaceLineEndings("\n").Split('\n');
            var kept = string.Join('\n', lines.Take(maxLines));
            if (kept.Length > maxChars) kept = kept[..(char.IsHighSurrogate(kept[maxChars - 1]) ? maxChars - 1 : maxChars)];
            else if (lines.Length <= maxLines) return text;
            // A cut inside a code block closes it, so that the ellipsis is not part of the code.
            var fenced = kept.Split('\n').Count(l => l.TrimStart().StartsWith("```", StringComparison.Ordinal)) % 2 == 1;
            return kept + (fenced ? "\n```\n" : "\n") + ellipsis;
        }
    }

    /// <summary>Switches the one shared <see cref="Theme"/>, so every component draws with the new colours from the next line on.</summary>
    private sealed class ThemeCommand : ISlashCommand
    {
        public string Name => "theme";
        public string Description => "Show or switch the colour theme";
        public string Usage => "/theme [light|dark|auto]";
        public async Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx)
        {
            if (ctx.Services.Settings is not { } settings) { ctx.Say("Settings are not available.", ctx.Theme.Warning); return; }
            var env = ctx.Services.ReadEnvironment;
            var pinned = Theme.FromEnvironment(env);
            if (args.Count == 0)
            {
                var saved = (await settings.LoadAsync(ctx.CancellationToken)).Theme;
                ctx.Say($"Theme: {Current(ctx)} (setting: {Text(saved)}{(pinned is { } p ? $", ASS_THEME: {Text(p)}" : "")})");
            }
            else if (Theme.Parse(args[0]) is { } choice)
            {
                await settings.SaveSettingAsync("Theme", Text(choice), ctx.CancellationToken);
                ctx.Theme.SwitchTo(Theme.IsLight(choice, env));
                ctx.Say($"Theme set to {Text(choice)}{(choice == ThemeSetting.Auto ? $" ({Current(ctx)})" : "")}.", ctx.Theme.Success);
                if (pinned is { } p && p != choice)
                    ctx.Say($"The environment variable ASS_THEME={Text(p)} wins over the saved setting: the next start uses it again. Change or unset it.", ctx.Theme.Warning);
                else if (pinned is null && (await settings.LoadAsync(ctx.CancellationToken)).Theme != choice)
                    ctx.Say("The saved setting is overridden by the environment variable ASS_Ass__Theme: the next start uses it again. Change or unset it.", ctx.Theme.Warning);
            }
            else
            {
                ctx.Say($"Unknown theme '{args[0]}'. Use light, dark or auto.", ctx.Theme.Warning);
                return;
            }
            if (!ctx.Theme.UseColor) ctx.Say("Colours are off (NO_COLOR or a terminal without colours), so the themes look the same.", ctx.Theme.Dim);
        }

        private static string Current(SlashContext ctx) => ctx.Theme.Light ? "light" : "dark";
        private static string Text(ThemeSetting setting) => setting.ToString().ToLowerInvariant();
    }

    private sealed class ModelCommand : ISlashCommand
    {
        public string Name => "model";
        public CommandGroup Group => CommandGroup.ModelAndMode;
        public string Description => "Show or change the model";
        public string Usage => "/model [name]";
        public async Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx)
        {
            if (args.Count == 0) { ctx.Say($"Current model: {ctx.Session.Model}"); return; }
            var res = await ctx.Session.SetModelAsync(args[0], ctx.CancellationToken);
            if (res.Warning is not null) ctx.Say(res.Warning, ctx.Theme.Warning);
            ctx.Say(res.Accepted ? $"Model set to {args[0]}." : "Model unchanged.", res.Accepted ? ctx.Theme.Success : ctx.Theme.Dim);
        }
    }

    private sealed class CompactCommand : ISlashCommand
    {
        public string Name => "compact";
        public CommandGroup Group => CommandGroup.Session;
        public string Description => "Summarise the conversation and continue in a fresh session";
        public async Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx)
        {
            var message = await ctx.Session.CompactAsync(ctx.CancellationToken);
            ctx.Say(message, ctx.Theme.Dim);
        }
    }

    private sealed class UndoCommand : ISlashCommand
    {
        public string Name => "undo";
        public CommandGroup Group => CommandGroup.Changes;
        public string Description => "Undo the last change set";
        public async Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx)
        {
            var r = await ctx.Undo.UndoAsync(ctx.CancellationToken);
            ctx.Say(r.Message, r.Success ? ctx.Theme.Success : ctx.Theme.Error);
        }
    }
}
