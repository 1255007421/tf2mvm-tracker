using System.Text;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Services;

public sealed class ConsoleLogWatcher(string logPath)
{
    private const int MaxBytesPerPoll = 1_048_576;
    private const int MaxLineBytes = 64 * 1024;
    private static readonly TimeSpan FlushDelay = TimeSpan.FromSeconds(1);

    private readonly StatusParser _parser = new();
    private readonly MemoryStream _line = new();
    private byte[] _bookmark = [];
    private long _offset;
    private bool _skipLine;
    private bool _initialized;
    private DateTimeOffset? _lastInput;

    public IReadOnlyList<StatusSnapshot> Poll(DateTimeOffset now)
    {
        var snapshots = new List<StatusSnapshot>();
        if (!File.Exists(logPath))
        {
            ClearPosition();
            _initialized = true;
            return snapshots;
        }

        using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (!_initialized)
        {
            _offset = stream.Length;
            SaveBookmark(stream);
            _skipLine = _bookmark.Length > 0 && _bookmark[^1] != (byte)'\n';
            _initialized = true;
            return snapshots;
        }

        if (!HasBookmark(stream))
            ClearPosition();

        stream.Position = _offset;
        var buffer = new byte[8192];
        var remaining = MaxBytesPerPoll;
        while (remaining > 0)
        {
            var count = stream.Read(buffer.AsSpan(0, Math.Min(remaining, buffer.Length)));
            if (count == 0)
                break;
            remaining -= count;
            _lastInput = now;
            for (var i = 0; i < count; i++)
                PushByte(buffer[i], snapshots);
        }

        if (_offset != stream.Position)
        {
            _offset = stream.Position;
            SaveBookmark(stream);
        }

        if (_lastInput is { } last && now - last >= FlushDelay)
        {
            if (_parser.Finish() is { } snapshot)
                snapshots.Add(snapshot);
            _lastInput = null;
        }

        return snapshots;
    }

    private void PushByte(byte value, List<StatusSnapshot> snapshots)
    {
        if (value == (byte)'\n')
        {
            if (!_skipLine)
            {
                var text = Encoding.UTF8.GetString(_line.GetBuffer(), 0, (int)_line.Length);
                if (_parser.PushLine(text) is { } snapshot)
                    snapshots.Add(snapshot);
            }

            _line.SetLength(0);
            _skipLine = false;
        }
        else if (!_skipLine && _line.Length < MaxLineBytes)
        {
            _line.WriteByte(value);
        }
        else
        {
            _skipLine = true;
        }
    }

    private bool HasBookmark(FileStream stream)
    {
        if (stream.Length < _offset)
            return false;

        stream.Position = _offset - _bookmark.Length;
        Span<byte> current = stackalloc byte[_bookmark.Length];
        return stream.ReadAtLeast(current, current.Length, false) == current.Length &&
               current.SequenceEqual(_bookmark);
    }

    private void SaveBookmark(FileStream stream)
    {
        var length = (int)Math.Min(_offset, 64);
        stream.Position = _offset - length;
        var bytes = new byte[length];
        var read = stream.ReadAtLeast(bytes, length, false);
        if (read == length)
            _bookmark = bytes;
        else
            ClearPosition();
    }

    private void ClearPosition()
    {
        _offset = 0;
        _bookmark = [];
        _line.SetLength(0);
        _skipLine = false;
        _lastInput = null;
        _parser.Finish();
    }
}
