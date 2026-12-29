using System.Globalization;
using System.Text.Json;
using Ass.Agent.Tools;
using Ass.Cli.Ui;

namespace Ass.Cli.Adapters;

/// <summary>
/// How a tool call is worded on screen: "Read src/Foo.cs:10-50" instead of "read_file(path=src/Foo.cs, offset_line=10, max_lines=41)".
/// A tool without an entry here (MCP, skills, rarely used ones), or a call without the argument the wording needs, keeps its own name and
/// its arguments as "key=value".
/// </summary>
internal static class ToolLabels
{
    private const int MaxListed = 3;

    /// <summary>The name shown for the tool, also where no arguments are at hand (a rejected call).</summary>
    public static string Name(string tool) => tool switch
    {
        ToolNames.ReadFile or ToolNames.ReadFiles => "Read",
        ToolNames.WriteFile => "Write",
        ToolNames.EditFile or ToolNames.EditFiles => "Edit",
        ToolNames.Glob => "Find",
        ToolNames.Grep => "Search",
        ToolNames.SearchCode => "Search code",
        ToolNames.RunShell => "Shell",
        ToolNames.ShellStart => "Shell start",
        ToolNames.ShellOutput => "Shell output",
        ToolNames.ShellStop => "Shell stop",
        ToolNames.GitStatus => "Git status",
        ToolNames.GitDiff => "Git diff",
        ToolNames.GitCommit => "Git commit",
        ToolNames.GitCreateBranch => "Git branch",
        ToolNames.FindSymbols => "Find symbol",
        ToolNames.GoToDefinition => "Definition",
        ToolNames.FindReferences => "References",
        ToolNames.FindImplementations => "Implementations",
        ToolNames.GetOutline => "Outline",
        ToolNames.GetDiagnostics => "Diagnostics",
        ToolNames.RepoMap => "Map",
        ToolNames.BuildProject => "Build",
        ToolNames.RunTests => "Test",
        ToolNames.RunAffectedTests => "Test affected",
        ToolNames.ListTests => "List tests",
        ToolNames.CopyPath or ToolNames.CopyPaths => "Copy",
        ToolNames.MovePath or ToolNames.MovePaths => "Move",
        ToolNames.DeletePath or ToolNames.DeletePaths => "Delete",
        ToolNames.CreateDirectory => "Create directory",
        ToolNames.ListDirectory => "List",
        ToolNames.Delegate or ToolNames.DelegateTasks => "Delegate",
        ToolNames.DelegateEdits => "Delegate edits",
        _ => TerminalText.OneLine(tool),
    };

    public static ToolCallStatus Describe(string tool, IReadOnlyDictionary<string, object?>? args)
    {
        var target = Target(tool, args);
        return target is null
            ? new ToolCallStatus(TerminalText.OneLine(tool), ToolArguments.Summarize(args), ToolCallState.Started)
            : new ToolCallStatus(Name(tool), null, ToolCallState.Started, Target: target);
    }

    /// <summary>What the call works on; "" when that goes without saying (git status), null when there is no wording for it.</summary>
    private static string? Target(string tool, IReadOnlyDictionary<string, object?>? args)
    {
        string? Arg(string key) => ToolArguments.GetString(args, key) is { } v && !string.IsNullOrWhiteSpace(v) ? ToolArguments.Clean(v, 120) : null;
        bool Flag(string key) => bool.TryParse(Arg(key), out var on) && on;
        string With(string? value, string prefix = " in ") => value is null ? "" : prefix + value;
        string? Symbol() => Arg("qualified_name") ?? (Arg("path") is { } p ? p + With(Arg("line"), ":") : null);
        string? Pair() => Arg("source") is { } s && Arg("destination") is { } d ? $"{s} to {d}" : null;

        return tool switch
        {
            ToolNames.ReadFile => Arg("path") is { } p ? p + Range(Arg("offset_line"), Arg("max_lines")) : null,
            ToolNames.ReadFiles => List(ToolArguments.Items(args, "files"), f => Field(f, "path") is { } p ? p + Range(Field(f, "offset_line"), Field(f, "max_lines")) : null),
            ToolNames.WriteFile or ToolNames.EditFile or ToolNames.GetOutline or ToolNames.DeletePath or ToolNames.CreateDirectory => Arg("path"),
            ToolNames.EditFiles => List(EditBatch.Paths(args), p => ToolArguments.Clean(p, 120)),
            ToolNames.Glob => Arg("pattern"),
            ToolNames.Grep => Arg("pattern") is { } text ? $"\"{text}\"{With(Arg("glob"))}" : null,
            ToolNames.SearchCode or ToolNames.FindSymbols => Arg("query") is { } query ? $"\"{query}\"{With(Arg("path"))}" : null,
            ToolNames.RunShell or ToolNames.ShellStart => Arg("command") is { } command ? command + (Arg("working_directory") is { } dir ? $" (in {dir})" : "") : null,
            ToolNames.ShellOutput => Arg("id") ?? "",
            ToolNames.ShellStop => Arg("id"),
            ToolNames.GitStatus => "",
            ToolNames.GitDiff => string.Join(' ', new[] { Arg("path"), Flag("staged") ? "(staged)" : null }.OfType<string>()),
            ToolNames.GitCommit => Arg("message") is { } message ? $"\"{message}\"" : null,
            ToolNames.GitCreateBranch => Arg("name"),
            ToolNames.GoToDefinition or ToolNames.FindImplementations => Symbol(),
            ToolNames.FindReferences => Symbol() is { } symbol ? symbol + With(Arg("within")) : null,
            ToolNames.GetDiagnostics or ToolNames.ListDirectory or ToolNames.RepoMap => Arg("path") ?? "",
            ToolNames.BuildProject => Arg("project") ?? "",
            ToolNames.ListTests => (Arg("project") + With(Arg("filter"), " matching ")).TrimStart(),
            ToolNames.RunTests => (Arg("project") + With(List(ToolArguments.Items(args, "filters"), f => ToolArguments.Clean(f.ToString(), 120)), " matching ")).TrimStart(),
            ToolNames.RunAffectedTests => List(ToolArguments.Items(args, "paths"), p => ToolArguments.Clean(p.ToString(), 120)) is { } paths ? "by " + paths : "",
            ToolNames.CopyPath or ToolNames.MovePath => Pair(),
            ToolNames.CopyPaths or ToolNames.MovePaths => List(ToolArguments.Items(args, "items"), i => Field(i, "source") is { } s && Field(i, "destination") is { } d ? $"{s} to {d}" : null),
            ToolNames.DeletePaths => List(ToolArguments.Items(args, "paths"), p => ToolArguments.Clean(p.ToString(), 120)),
            ToolNames.Delegate => Arg("task"),
            ToolNames.DelegateTasks or ToolNames.DelegateEdits => ToolArguments.Items(args, "tasks") is { Count: > 0 } tasks ? $"{tasks.Count} {(tasks.Count == 1 ? "task" : "tasks")}" : null,
            _ => null,
        };
    }

    private static string Range(string? offset, string? count)
    {
        var from = Number(offset);
        var lines = Number(count);
        return lines is { } n ? $":{from ?? 1}-{(from ?? 1) + n - 1}" : from is > 1 ? $":{from}-" : "";
    }

    private static long? Number(string? text) => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n is > 0 and < int.MaxValue ? n : null;

    /// <summary>The first few entries and how many more there are; null for an empty list or when one of the shown entries has no wording.</summary>
    private static string? List<T>(IReadOnlyList<T> items, Func<T, string?> describe)
    {
        if (items.Count == 0) return null;
        var shown = items.Take(MaxListed).Select(describe).ToList();
        return shown.Contains(null) ? null : string.Join(", ", shown) + (items.Count > MaxListed ? $" and {items.Count - MaxListed} more" : "");
    }

    private static string? Field(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.String or JsonValueKind.Number ? ToolArguments.Clean(v.ToString(), 120) : null;
}
