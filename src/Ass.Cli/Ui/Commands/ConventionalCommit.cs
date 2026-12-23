using System.Text.RegularExpressions;

namespace Ass.Cli.Ui.Commands;

/// <summary>Recognises the Conventional Commits form (<c>type(scope): subject</c>).</summary>
public static partial class ConventionalCommit
{
    [GeneratedRegex(@"^(feat|fix|docs|style|refactor|perf|test|build|ci|chore|revert)(\([^)\r\n]+\))?!?: \S.*", RegexOptions.IgnoreCase)]
    private static partial Regex Pattern();

    public static bool IsConventional(string message) => Pattern().IsMatch(message.ReplaceLineEndings("\n").Split('\n')[0]);
}
