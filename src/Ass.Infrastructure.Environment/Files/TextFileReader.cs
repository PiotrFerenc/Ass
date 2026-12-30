using System.Buffers;
using System.Text;
using Ass.Application.Common;

namespace Ass.Infrastructure.Environment;

/// <summary>Reads text files for scanning (grep, knowledge-base search) into pooled buffers, giving up early on binary files.</summary>
internal static class TextFileReader
{
    public const int BinaryProbeBytes = TextEncoding.BinaryProbeBytes;

    /// <summary>
    /// Reads a text file in any encoding <see cref="TextEncoding"/> knows (a leading BOM is dropped; in an unknown one invalid bytes become U+FFFD) into a buffer rented from <see cref="ArrayPool{T}.Shared"/>,
    /// which the caller must return. Only the first <see cref="BinaryProbeBytes"/> bytes are read when the file turns out to be binary.
    /// Returns false for binary, oversized and unreadable files.
    /// </summary>
    public static bool TryRead(string path, long maxBytes, out char[] chars, out int length)
    {
        chars = [];
        length = 0;
        byte[]? bytes = null;
        try
        {
            var info = new FileInfo(path);
            if (info.Length == 0) return !IsSpecial(info);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0);
            var size = fs.Length;
            if (size > maxBytes) return false;
            bytes = ArrayPool<byte>.Shared.Rent((int)size);
            var total = Fill(fs, bytes, 0, (int)Math.Min(size, BinaryProbeBytes));
            var wide = TextEncoding.HasUtf16Mark(bytes.AsSpan(0, total));
            if (!wide && bytes.AsSpan(0, total).Contains((byte)0)) return false;
            if (total < size) total += Fill(fs, bytes, total, (int)size - total);

            if (wide || !TextEncoding.Utf8Valid(bytes.AsSpan(0, total)))
            {
                if (TextEncoding.Decode(bytes.AsSpan(0, total)) is { } decoded)
                {
                    chars = ArrayPool<char>.Shared.Rent(decoded.Text.Length);
                    decoded.Text.CopyTo(chars);
                    length = decoded.Text.Length;
                    return true;
                }
                if (wide) return false;
            }

            var start = total >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
            chars = ArrayPool<char>.Shared.Rent(total - start); // UTF-8 never decodes to more chars than bytes
            length = Encoding.UTF8.GetChars(bytes, start, total - start, chars, 0);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (chars.Length > 0) { ArrayPool<char>.Shared.Return(chars); chars = []; }
            return false;
        }
        finally
        {
            if (bytes is not null) ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    /// <summary>
    /// True for a named pipe, socket or device. Opening a pipe for reading waits for a writer, possibly for ever, so this is asked before a file
    /// is read. Such entries have the length 0, so only empty files pay for the question.
    /// </summary>
    public static bool IsSpecial(FileInfo file)
    {
        if (OperatingSystem.IsWindows() || file.Length > 0) return false;
        try
        {
            // Opened for reading and writing a pipe does not wait; only a regular file can seek.
            using var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
            return !fs.CanSeek;
        }
        catch (UnauthorizedAccessException) { return false; }   // cannot tell; it is reported as an empty file, which needs no reading either
        catch (IOException) { return true; }                     // a socket cannot be opened
    }

    private static int Fill(FileStream fs, byte[] buffer, int offset, int count)
    {
        var read = 0;
        while (read < count)
        {
            var n = fs.Read(buffer, offset + read, count - read);
            if (n == 0) break;
            read += n;
        }
        return read;
    }
}
