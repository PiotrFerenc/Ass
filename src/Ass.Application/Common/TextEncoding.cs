using System.Globalization;
using System.Text;
using System.Text.Unicode;
using Ass.Domain.Common;

namespace Ass.Application.Common;

/// <summary>The text of a file and the encoding (with its byte order mark, if the file has one) that turns it back into the same bytes.</summary>
public sealed record DecodedText(string Text, Encoding Encoding)
{
    /// <summary>The name of the encoding; null for UTF-8, which needs no mention.</summary>
    public string? Name => Encoding is UTF8Encoding ? null : Encoding.WebName;
}

/// <summary>
/// The one place that decides how the bytes of a workspace file become text and back. UTF-8, and UTF-16 with a byte order mark, are recognised
/// for certain. Anything else without control characters is taken for an 8-bit code page of Central Europe (windows-1250 or iso-8859-2): the
/// letters may be guessed wrong for a file from elsewhere, but decoding is only accepted when encoding gives the same bytes again, so what an
/// edit does not touch is never damaged.
/// </summary>
public static class TextEncoding
{
    /// <summary>A NUL byte within this many leading bytes marks a file as binary.</summary>
    public const int BinaryProbeBytes = 8000;

    public const string NotEncodableCode = "file.not_encodable";

    private static readonly Encoding Utf8 = new UTF8Encoding(false, true), Utf8WithMark = new UTF8Encoding(true, true);
    private static readonly Encoding Utf16Little = new UnicodeEncoding(false, true, true), Utf16Big = new UnicodeEncoding(true, true, true);
    private static readonly Encoding Windows1250 = CodePage(1250), Iso88592 = CodePage(28592);

    private static Encoding CodePage(int number) =>
        CodePagesEncodingProvider.Instance.GetEncoding(number, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;

    /// <summary>The text of the bytes; null when they are not text in a known encoding.</summary>
    public static DecodedText? Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Utf8WithMark.Preamble)) return Exact(bytes, Utf8WithMark);
        if (HasUtf16Mark(bytes)) return Exact(bytes, bytes[0] == 0xFF ? Utf16Little : Utf16Big) is { } wide && !wide.Text.Contains('\0') ? wide : null;
        if (bytes[..Math.Min(bytes.Length, BinaryProbeBytes)].Contains((byte)0)) return null;
        if (Utf8Valid(bytes)) return new DecodedText(Utf8.GetString(bytes), Utf8);
        return HasControlCharacters(bytes) ? null : Exact(bytes, LooksLikeIso88592(bytes) ? Iso88592 : Windows1250);
    }

    /// <summary>Like <see cref="Decode"/>, for readers that never write the text back: what is not recognised is read as UTF-8 with replacement characters.</summary>
    public static string DecodeForReading(ReadOnlySpan<byte> bytes) => Decode(bytes)?.Text ?? Encoding.UTF8.GetString(bytes);

    public static bool HasUtf16Mark(ReadOnlySpan<byte> bytes) => bytes.StartsWith(Utf16Little.Preamble) || bytes.StartsWith(Utf16Big.Preamble);

    public static bool Utf8Valid(ReadOnlySpan<byte> bytes) => System.Text.Unicode.Utf8.IsValid(bytes);

    /// <summary>The bytes of a file with this text, byte order mark included, or which character the encoding does not have.</summary>
    public static Result<byte[]> Encode(string displayPath, string text, Encoding encoding)
    {
        try { return (byte[])[.. encoding.Preamble, .. encoding.GetBytes(text)]; }
        catch (EncoderFallbackException ex)
        {
            var (shown, code) = ex.CharUnknownHigh != '\0'
                ? (new string([ex.CharUnknownHigh, ex.CharUnknownLow]), char.ConvertToUtf32(ex.CharUnknownHigh, ex.CharUnknownLow)) : (ex.CharUnknown.ToString(), ex.CharUnknown);
            return Result<byte[]>.Fail(NotEncodableCode, string.Create(CultureInfo.InvariantCulture,
                $"'{displayPath}' is encoded as {encoding.WebName}, which has no '{shown}' (U+{code:X4}). Use only characters of that encoding, or convert the file to UTF-8 first."));
        }
    }

    private static DecodedText? Exact(ReadOnlySpan<byte> bytes, Encoding encoding)
    {
        try
        {
            var body = bytes[encoding.Preamble.Length..];
            var text = encoding.GetString(body);
            return encoding.GetBytes(text).AsSpan().SequenceEqual(body) ? new DecodedText(text, encoding) : null;
        }
        catch (Exception ex) when (ex is DecoderFallbackException or EncoderFallbackException) { return null; }
    }

    /// <summary>Control characters other than white space and escape do not occur in text, but almost always in compressed or compiled data.</summary>
    private static bool HasControlCharacters(ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
            if (b is < 0x20 and not ((byte)'\t' or (byte)'\n' or (byte)'\r' or 0x0B or 0x0C or 0x1B) or 0x7F) return true;
        return false;
    }

    /// <summary>
    /// The two code pages differ in the letters "ąśźĄŚŹ" of Polish (and a few of its neighbours). Windows puts four of them where ISO has control
    /// characters; the others are told apart by what is a letter in one and a sign ("±", "¶") in the other, when it stands next to a letter.
    /// </summary>
    private static bool LooksLikeIso88592(ReadOnlySpan<byte> bytes)
    {
        var (iso, windows) = (0, 0);
        for (var i = 0; i < bytes.Length; i++)
        {
            var b = bytes[i];
            if (b is >= 0x80 and < 0xA0) return false;
            if (b is not (0xA1 or 0xA6 or 0xAC or 0xB1 or 0xB6 or 0xBC or 0xA5 or 0xB9)) continue;
            if (!(i > 0 && IsLetter(bytes[i - 1])) && !(i + 1 < bytes.Length && IsLetter(bytes[i + 1]))) continue;
            if (b is 0xA5 or 0xB9) windows++; else iso++;
        }
        return iso > windows;

        static bool IsLetter(byte b) => char.IsAsciiLetter((char)b) || b is >= 0xC0 and not (0xD7 or 0xF7);
    }
}
