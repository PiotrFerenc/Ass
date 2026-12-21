namespace Core;

/// <summary>Parsed command line of the tool.</summary>
public sealed record CliOptions(string? Path, bool LinesOnly, bool ShowHelp, string? Error)
{
    public const string Usage = "Usage: wordstat [--lines-only] [--help] <file>";

    public static CliOptions Parse(IReadOnlyList<string> args)
    {
        string? path = null;
        var linesOnly = false;
        var showHelp = false;
        foreach (var arg in args)
        {
            switch (arg)
            {
                case "--lines-only": linesOnly = true; break;
                case "--help" or "-h": showHelp = true; break;
                default:
                    if (arg.StartsWith('-')) return new CliOptions(null, false, false, $"Unknown option '{arg}'.");
                    if (path is not null) return new CliOptions(null, false, false, "Only one file can be given.");
                    path = arg;
                    break;
            }
        }
        if (path is null && !showHelp) return new CliOptions(null, linesOnly, false, "No file given.");
        return new CliOptions(path, linesOnly, showHelp, null);
    }
}
