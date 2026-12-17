using System.Text.RegularExpressions;

namespace Ass.Application.Features.Ef;

/// <summary>One migration from <c>dotnet ef migrations list</c>. Applied is null when the database state is unknown (no connection).</summary>
public sealed record EfMigrationEntry(string Id, bool? Applied);

/// <summary>Pure parsers for <c>dotnet ef</c> console output plus secret redaction. No I/O.</summary>
public static class EfOutputParser
{
    private static readonly Regex MigrationLine = new(@"^(?:data:\s*)?(?<id>\d{8,}_[A-Za-z0-9_]+)(?<pending>\s+\(Pending\))?\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Applying = new(@"Applying migration '(?<id>[^']+)'", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Removing = new(@"Removing migration '(?<id>[^']+)'", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Writing = new(@"Writing (?:migration|migration metadata|model snapshot) to '(?<path>[^']+)'", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex InfoLine = new(@"^(?:data:\s*)?(?<key>Provider name|Database name|Data source|Options)\s*:\s*(?<value>.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Noise = new(@"^(?:Build started\.\.\.|Build succeeded\.|Done\.|warn: .*|info: .*|dbug: .*)\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SecretPair = new(
        @"(?<key>\b(?:password|pwd|user\s*id|uid|user|secret|account\s*key|accountkey|shared\s*access\s*key|sharedaccesskey|access\s*token|token|api\s*key|apikey|client\s*secret)\s*=\s*)(?<value>""[^""]*""|'[^']*'|[^;\r\n]*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex UrlCredentials = new(@"(?<scheme>[A-Za-z][A-Za-z0-9+.\-]*://)[^/\s:@]+:[^/\s@]+@", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Replaces credential values (Password=..., User Id=..., tokens, scheme://user:pass@) with ***.</summary>
    public static string Redact(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var t = SecretPair.Replace(text, m => m.Groups["key"].Value + "***");
        return UrlCredentials.Replace(t, m => m.Groups["scheme"].Value + "***@");
    }

    /// <summary>The dotnet-ef tool is not installed (or no manifest restores it).</summary>
    public static bool IsToolMissing(string output) =>
        output.Contains("No executable found matching command \"dotnet-ef\"", StringComparison.OrdinalIgnoreCase)
        || output.Contains("Could not execute because the specified command or file was not found", StringComparison.OrdinalIgnoreCase)
        || output.Contains("dotnet-ef does not exist", StringComparison.OrdinalIgnoreCase)
        || (output.Contains("dotnet-ef", StringComparison.OrdinalIgnoreCase) && output.Contains("not found", StringComparison.OrdinalIgnoreCase));

    public const string InstallHint = "Install it with 'dotnet tool install --global dotnet-ef' (or add it to a local manifest: 'dotnet new tool-manifest' then 'dotnet tool install dotnet-ef'). It is not installed automatically.";

    /// <summary>Parses <c>migrations list</c>. <paramref name="stateKnown"/> = the command was run with a database connection (so no "(Pending)" means applied).</summary>
    public static IReadOnlyList<EfMigrationEntry> ParseMigrations(string output, bool stateKnown)
    {
        var list = new List<EfMigrationEntry>();
        foreach (var raw in Lines(output))
        {
            var m = MigrationLine.Match(raw.Trim());
            if (!m.Success) continue;
            list.Add(new EfMigrationEntry(m.Groups["id"].Value, stateKnown ? !m.Groups["pending"].Success : null));
        }
        return list;
    }

    /// <summary>Migrations applied by <c>database update</c>, in order.</summary>
    public static IReadOnlyList<string> ParseApplied(string output) =>
        Applying.Matches(output).Select(m => m.Groups["id"].Value).ToList();

    public static string? ParseRemoved(string output)
    {
        var m = Removing.Match(output);
        return m.Success ? m.Groups["id"].Value : null;
    }

    /// <summary>Files written by <c>migrations add --verbose</c> (as printed, usually absolute), de-duplicated in order.</summary>
    public static IReadOnlyList<string> ParseWrittenFiles(string output) =>
        Writing.Matches(output).Select(m => m.Groups["path"].Value).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>Key/value lines of <c>dbcontext info</c> (Provider name, Database name, Data source, Options), redacted.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> ParseDbInfo(string output)
    {
        var items = new List<KeyValuePair<string, string>>();
        foreach (var raw in Lines(output))
        {
            var m = InfoLine.Match(raw.Trim());
            if (m.Success) items.Add(new(m.Groups["key"].Value, Redact(m.Groups["value"].Value.Trim())));
        }
        return items;
    }

    /// <summary>Strips the tool's build/log chatter from the SQL emitted by <c>migrations script</c>.</summary>
    public static string ExtractSql(string output)
    {
        var kept = Lines(output).Where(l => !Noise.IsMatch(l.Trim())).ToList();
        while (kept.Count > 0 && kept[0].Trim().Length == 0) kept.RemoveAt(0);
        while (kept.Count > 0 && kept[^1].Trim().Length == 0) kept.RemoveAt(kept.Count - 1);
        return string.Join('\n', kept);
    }

    private static IEnumerable<string> Lines(string output) => output.Replace("\r\n", "\n").Split('\n');
}
