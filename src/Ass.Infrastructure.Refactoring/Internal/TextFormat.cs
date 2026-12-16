using System.Text;
using System.Text.RegularExpressions;

namespace Ass.Infrastructure.Refactoring.Internal;

/// <summary>Decoded file together with the facts needed to write it back unchanged (BOM, encoding, line endings).</summary>
internal sealed record DecodedFile(string Text, Encoding Encoding, string LineEnding);

internal static partial class TextFormat
{
    public static DecodedFile Decode(byte[] bytes)
    {
        Encoding enc;
        int skip;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) { enc = new UTF8Encoding(true); skip = 3; }
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) { enc = new UnicodeEncoding(false, true); skip = 2; }
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) { enc = new UnicodeEncoding(true, true); skip = 2; }
        else { enc = new UTF8Encoding(false); skip = 0; }
        var text = enc.GetString(bytes, skip, bytes.Length - skip);
        return new DecodedFile(text, enc, DetectLineEnding(text));
    }

    public static byte[] Encode(string text, Encoding encoding)
    {
        var preamble = encoding.GetPreamble();
        var body = encoding.GetBytes(text);
        var result = new byte[preamble.Length + body.Length];
        preamble.CopyTo(result, 0);
        body.CopyTo(result, preamble.Length);
        return result;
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
