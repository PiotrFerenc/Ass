using System.Text;

namespace Ass.Infrastructure.Environment;

/// <summary>One simple command of a compound command line (tokens already unquoted).</summary>
internal sealed class CommandSegment
{
    public List<string> Tokens { get; } = [];
    /// <summary>Operator that connected this segment to the previous one ("|", "&amp;&amp;", ";", ...), or null for the first.</summary>
    public string? PrecededBy { get; set; }
    public string Text => string.Join(' ', Tokens);
}

internal sealed class ParsedCommand
{
    public List<CommandSegment> Segments { get; } = [];
    /// <summary>Texts of $(...), `...`, &lt;(...) substitutions that must be evaluated as commands too.</summary>
    public List<string> Substitutions { get; } = [];
    /// <summary>Non-trivial redirections, subshells, heredocs, unterminated quotes: never auto-allowed.</summary>
    public bool HasUnsafeConstruct { get; set; }
    public bool HasSubstitution => Substitutions.Count > 0;
}

/// <summary>Conservative POSIX-ish shell splitter. Understands quotes, separators, substitutions and redirections.</summary>
internal static class ShellCommandParser
{
    public static ParsedCommand Parse(string command)
    {
        var result = new ParsedCommand();
        var seg = new CommandSegment();
        var token = new StringBuilder();
        var hasToken = false;
        string? nextOp = null;

        void EndToken()
        {
            if (hasToken) seg.Tokens.Add(token.ToString());
            token.Clear(); hasToken = false;
        }
        void EndSegment(string? op)
        {
            EndToken();
            if (seg.Tokens.Count > 0) { seg.PrecededBy = nextOp; result.Segments.Add(seg); seg = new CommandSegment(); }
            nextOp = op;
        }

        var i = 0;
        while (i < command.Length)
        {
            var c = command[i];
            if (c == '\\')
            {
                if (i + 1 < command.Length)
                {
                    if (command[i + 1] == '\n') { i += 2; continue; }
                    token.Append(command[i + 1]); hasToken = true; i += 2; continue;
                }
                i++; continue;
            }
            // $'...' (ANSI-C quoting) and $"..." (locale quoting) are quoted differently by bash than by this parser,
            // and an unquoted '#' starts a comment: the parser cannot tell what would really run, so never auto-allow.
            if (c == '$' && i + 1 < command.Length && command[i + 1] is '\'' or '"') result.HasUnsafeConstruct = true;
            if (c == '#' && !hasToken) result.HasUnsafeConstruct = true;
            if (c == '\'')
            {
                var end = command.IndexOf('\'', i + 1);
                if (end < 0) { result.HasUnsafeConstruct = true; token.Append(command[(i + 1)..]); hasToken = true; i = command.Length; break; }
                token.Append(command[(i + 1)..end]); hasToken = true; i = end + 1; continue;
            }
            if (c == '"')
            {
                hasToken = true; i++;
                var closed = false;
                while (i < command.Length)
                {
                    var d = command[i];
                    if (d == '\\' && i + 1 < command.Length) { token.Append(command[i + 1]); i += 2; continue; }
                    if (d == '"') { closed = true; i++; break; }
                    if (d == '$' && i + 1 < command.Length && command[i + 1] == '(') { i = ReadSubstitution(command, i + 1, result, token); continue; }
                    if (d == '`') { i = ReadBacktick(command, i, result, token); continue; }
                    token.Append(d); i++;
                }
                if (!closed) result.HasUnsafeConstruct = true;
                continue;
            }
            if (c == '$' && i + 1 < command.Length && command[i + 1] == '(') { hasToken = true; i = ReadSubstitution(command, i + 1, result, token); continue; }
            if (c == '`') { hasToken = true; i = ReadBacktick(command, i, result, token); continue; }
            if ((c == '<' || c == '>') && i + 1 < command.Length && command[i + 1] == '(')
            {
                hasToken = true; i = ReadSubstitution(command, i + 1, result, token); continue;
            }
            if (char.IsWhiteSpace(c))
            {
                if (c == '\n') EndSegment(";"); else EndToken();
                i++; continue;
            }
            if (c == ';') { EndSegment(";"); i++; continue; }
            if (c == '|') { var op = i + 1 < command.Length && (command[i + 1] == '|' || command[i + 1] == '&') ? command.Substring(i, 2) : "|"; EndSegment(op == "|&" ? "|" : op); i += op.Length; continue; }
            if (c == '&')
            {
                if (i + 1 < command.Length && command[i + 1] == '&') { EndSegment("&&"); i += 2; continue; }
                if (i + 1 < command.Length && command[i + 1] == '>') { i = ReadRedirect(command, i + 1, token, ref hasToken, result); continue; }
                EndSegment("&"); i++; continue;
            }
            if (c == '>' || c == '<')
            {
                // A pure-digit token directly before the operator is a file descriptor (2>&1).
                if (hasToken && token.ToString().All(char.IsDigit)) { token.Clear(); hasToken = false; }
                else EndToken();
                i = ReadRedirect(command, i, token, ref hasToken, result);
                continue;
            }
            if (c is '(' or ')' or '{' or '}')
            {
                // Subshells and groups: segments are still split, but never auto-allowed.
                if ((c is '{' or '}') && (hasToken || (i + 1 < command.Length && !char.IsWhiteSpace(command[i + 1]) && c == '{')))
                { token.Append(c); hasToken = true; i++; continue; }
                result.HasUnsafeConstruct = true; EndSegment(";"); i++; continue;
            }
            token.Append(c); hasToken = true; i++;
        }
        EndSegment(null);
        return result;
    }

    /// <summary>openParen is the index of the '(' that starts the substitution.</summary>
    private static int ReadSubstitution(string s, int openParen, ParsedCommand result, StringBuilder token)
    {
        var open = openParen;
        var depth = 0; var j = open;
        for (; j < s.Length; j++)
        {
            if (s[j] == '(') depth++;
            else if (s[j] == ')' && --depth == 0) break;
        }
        if (j >= s.Length) { result.HasUnsafeConstruct = true; result.Substitutions.Add(s[(open + 1)..]); return s.Length; }
        result.Substitutions.Add(s[(open + 1)..j]);
        token.Append("$SUBST");
        return j + 1;
    }

    private static int ReadBacktick(string s, int start, ParsedCommand result, StringBuilder token)
    {
        var end = start + 1;
        while (end < s.Length && s[end] != '`') { if (s[end] == '\\') end++; end++; }
        if (end >= s.Length) { result.HasUnsafeConstruct = true; result.Substitutions.Add(s[(start + 1)..]); return s.Length; }
        result.Substitutions.Add(s[(start + 1)..end].Replace("\\`", "`"));
        token.Append("$SUBST");
        return end + 1;
    }

    private static int ReadRedirect(string s, int i, StringBuilder token, ref bool hasToken, ParsedCommand result)
    {
        // s[i] is '<' or '>'
        var j = i;
        while (j < s.Length && (s[j] == '<' || s[j] == '>')) j++;
        var op = s[i..j];
        if (op.Contains("<<")) result.HasUnsafeConstruct = true;
        if (j < s.Length && s[j] == '&')
        {
            // fd duplication such as 2>&1 or >&2 / >&-: harmless unless the target is a file name.
            var k = j + 1;
            while (k < s.Length && (char.IsDigit(s[k]) || s[k] == '-')) k++;
            if (k == j + 1) result.HasUnsafeConstruct = true; // >&file
            return k;
        }
        while (j < s.Length && (s[j] == ' ' || s[j] == '\t')) j++;
        var targetStart = j;
        while (j < s.Length && !char.IsWhiteSpace(s[j]) && s[j] is not (';' or '|' or '&' or '<' or '>' or '(' or ')')) j++;
        var target = s[targetStart..j].Trim('"', '\'');
        if (!(target == "/dev/null" && op.StartsWith('>'))) result.HasUnsafeConstruct = true;
        return j;
    }
}
