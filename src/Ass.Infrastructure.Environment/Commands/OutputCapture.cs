using System.Text;

namespace Ass.Infrastructure.Environment;

/// <summary>
/// Thread-safe capture of a command's output, capped in UTF-8 bytes. Output that fits is kept as it is; of a longer one the beginning (a third)
/// and the end stay, because errors usually come last. When a file is given, everything also goes there once the output is longer than
/// <c>saveOver</c> bytes, so that the omitted middle can still be read.
/// </summary>
internal sealed class OutputCapture : IDisposable
{
    internal const long MaxFileBytes = 10 * 1024 * 1024;   // the limit of read_file and grep

    private readonly object _gate = new();
    private readonly int _cap, _headMax, _tailMax;
    private readonly long _saveOver;
    private readonly Func<string?>? _createFile;
    private readonly StringBuilder _head = new(), _tail = new();
    private int _headBytes;
    private bool _headFull, _fileFailed, _closed;
    private long _bytes, _fileBytes;
    private StreamWriter? _file;

    /// <param name="createFile">Gives the path of the file to write to, or null when there can be none. Called at most once.</param>
    public OutputCapture(int maxBytes, long? saveOver = null, Func<string?>? createFile = null)
    {
        _cap = maxBytes;
        _headMax = maxBytes / 3;
        _tailMax = maxBytes - _headMax;
        _saveOver = Math.Min(saveOver ?? maxBytes, maxBytes);   // up to the cap nothing is dropped, so the file can still start with everything
        _createFile = createFile;
    }

    public bool Truncated { get { lock (_gate) return _bytes > _cap; } }
    public string? FilePath { get; private set; }

    public void Append(ReadOnlySpan<char> chars)
    {
        lock (_gate)
        {
            if (_closed || chars.IsEmpty) return;
            var size = Encoding.UTF8.GetByteCount(chars);
            if (_createFile is not null && !_fileFailed && _bytes + size > _saveOver) Save(chars, size);
            _bytes += size;

            if (!_headFull)
            {
                var taken = 0;
                foreach (var rune in chars.EnumerateRunes())
                {
                    if (_headBytes + rune.Utf8SequenceLength > _headMax) { _headFull = true; break; }
                    _headBytes += rune.Utf8SequenceLength;
                    taken += rune.Utf16SequenceLength;
                }
                taken = Math.Min(taken, chars.Length);
                _head.Append(chars[..taken]);
                chars = chars[taken..];
            }
            if (chars.IsEmpty) return;
            _tail.Append(chars);
            // A character is at least one byte, so more than _tailMax characters never fit; cut only now and then.
            if (_tail.Length > 2 * _tailMax + 4096) _tail.Remove(0, _tail.Length - _tailMax);
        }
    }

    private void Save(ReadOnlySpan<char> chars, int size)
    {
        try
        {
            if (_file is null)
            {
                if (_createFile!() is not { } path) { _fileFailed = true; return; }
                _file = new StreamWriter(path, append: false, new UTF8Encoding(false));
                FilePath = path;
                _file.Write(_head);
                _file.Write(_tail);
                _fileBytes = _bytes;
            }
            if (_fileBytes > MaxFileBytes) return;
            _fileBytes += size;
            if (_fileBytes > MaxFileBytes) _file.Write($"\n[file ends here: the output is longer than {MaxFileBytes / 1024 / 1024} MB]\n");
            else _file.Write(chars);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _fileFailed = true; }
    }

    public override string ToString()
    {
        lock (_gate)
        {
            if (_bytes <= _cap) return _head.ToString() + _tail;
            var tail = _tail.ToString();
            var start = tail.Length;
            var bytes = 0;
            while (start > 0)
            {
                var step = start > 1 && char.IsSurrogatePair(tail[start - 2], tail[start - 1]) ? 2 : 1;
                var size = Encoding.UTF8.GetByteCount(tail.AsSpan(start - step, step));
                if (bytes + size > _tailMax) break;
                bytes += size;
                start -= step;
            }
            return $"{_head}\n[... {_bytes - _headBytes - bytes} bytes of output omitted ...]\n{tail[start..]}";
        }
    }

    /// <summary>Closes the file; later output is ignored.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _closed = true;
            try { _file?.Dispose(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            _file = null;
        }
    }
}
