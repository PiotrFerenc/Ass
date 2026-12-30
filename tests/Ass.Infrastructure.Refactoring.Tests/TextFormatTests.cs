using System.Text;
using Ass.Application.Common;
using Ass.Infrastructure.Refactoring.Internal;

namespace Ass.Infrastructure.Refactoring.Tests;

/// <summary>What a file is written back with: its own byte order mark, encoding and line endings.</summary>
public class TextFormatTests
{
    public static TheoryData<Encoding, byte[]> Encodings => new()
    {
        { new UTF8Encoding(false), [] },
        { new UTF8Encoding(true), [0xEF, 0xBB, 0xBF] },
        { new UnicodeEncoding(bigEndian: false, byteOrderMark: true), [0xFF, 0xFE] },
        { new UnicodeEncoding(bigEndian: true, byteOrderMark: true), [0xFE, 0xFF] },
        { CodePagesEncodingProvider.Instance.GetEncoding(1250)!, [] },
    };

    [Theory]
    [MemberData(nameof(Encodings))]
    public void Decode_ThenEncode_GivesTheSameBytes_WithTheSameByteOrderMark(Encoding encoding, byte[] mark)
    {
        const string text = "class Zażółć\r\n{\r\n}\r\n";
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(text)).ToArray();
        Assert.Equal(mark, bytes.Take(mark.Length));

        var decoded = TextFormat.Decode(bytes);
        Assert.Equal(text, decoded.Text);
        Assert.Equal("\r\n", decoded.LineEnding);
        Assert.Equal(bytes, TextEncoding.Encode("a.cs", decoded.Text, decoded.Encoding).Value);
    }

    [Theory]
    [InlineData("", "\n")]
    [InlineData("one line", "\n")]
    [InlineData("a\nb\n", "\n")]
    [InlineData("a\r\nb\r\n", "\r\n")]
    [InlineData("a\rb\r", "\r")]
    [InlineData("a\r", "\r")]
    [InlineData("a\r\nb\nc\r\n", "\r\n")]
    [InlineData("a\nb\nc\r\n", "\n")]
    [InlineData("a\rb\rc\n", "\r")]
    [InlineData("a\r\nb\n", "\r\n")]
    public void DetectLineEnding_TakesTheMostFrequentOne_CrlfWinsATie(string text, string expected) =>
        Assert.Equal(expected, TextFormat.DetectLineEnding(text));

    [Fact]
    public void NormalizeLineEndings_ReplacesEveryKindOfBreak_Once()
    {
        Assert.Equal("a\r\nb\r\nc\r\nd", TextFormat.NormalizeLineEndings("a\r\nb\nc\rd", "\r\n"));
        Assert.Equal("a\nb\n\nc", TextFormat.NormalizeLineEndings("a\r\nb\r\n\r\nc", "\n"));
    }
}
