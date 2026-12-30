using System.Text;
using System.Text.RegularExpressions;
using Ass.Application.Common;

namespace Ass.Infrastructure.Refactoring.Internal;

/// <summary>Decoded file together with the facts needed to write it back unchanged (BOM, encoding, line endings).</summary>
internal sealed record DecodedFile(string Text, Encoding Encoding, string LineEnding);

internal static partial class TextFormat
{
    public static DecodedFile Decode(byte[] bytes)
    {
        // What cannot be decoded can still be shown and moved; ChangeApplier refuses to rewrite it.
        var decoded = TextEncoding.Decode(bytes) ?? new DecodedText(Encoding.UTF8.GetString(bytes), new UTF8Encoding(false));
        return new DecodedFile(decoded.Text, decoded.Encoding, DetectLineEnding(decoded.Text));
    }

    public static string DetectLineEnding(string text)
    {
        int crlf = 0, lf = 0, cr = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n') { crlf++; i++; } else cr++;
            }
            else if (text[i] == '\n') lf++;
        }
        if (crlf == 0 && lf == 0 && cr == 0) return "\n";
        if (crlf >= lf && crlf >= cr) return "\r\n";
        return lf >= cr ? "\n" : "\r";
    }

    public static string NormalizeLineEndings(string text, string lineEnding) =>
        LineBreak().Replace(text, lineEnding);

    [GeneratedRegex("\r\n|\r|\n")]
    private static partial Regex LineBreak();
}
