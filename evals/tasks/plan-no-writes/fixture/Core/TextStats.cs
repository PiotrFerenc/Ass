namespace Core;

public sealed record TextStats(int Lines, int Words, int Characters)
{
    public static TextStats Of(string text)
    {
        if (text.Length == 0) return new TextStats(0, 0, 0);
        var lines = text.Split('\n').Length;
        if (text.EndsWith('\n')) lines--;
        var words = text.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Length;
        return new TextStats(lines, words, text.Length);
    }

    public string Render(bool linesOnly) => linesOnly ? Lines.ToString() : $"{Lines} lines, {Words} words, {Characters} characters";
}
