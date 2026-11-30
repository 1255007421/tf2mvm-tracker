using System.Text;
using System.Text.RegularExpressions;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Services;

[Flags]
public enum ConsoleEventKind
{
    None = 0,
    RosterChanged = 1,
    MapLoaded = 2,
    MissionChanged = 4,
    MissionAnnouncement = 8,
    Disconnected = 16,
    WaveChanged = 32,
}

internal sealed record ConsoleObservation(ConsoleEventKind Kind = ConsoleEventKind.None,
    StatusSnapshot? Snapshot = null, string? CompletedMission = null, string? StartedMission = null, bool Completed = false);

public sealed record ConsolePollResult(
    IReadOnlyList<StatusSnapshot> Snapshots,
    ConsoleEventKind Events,
    string? CompletedMission = null,
    string? StartedMission = null)
{
    internal IReadOnlyList<ConsoleObservation> Observations { get; init; } = [];
}

public sealed class ConsoleLogWatcher(string logPath)
{
    private const int MaxBytesPerPoll = 1_048_576;
    private const int MaxLineBytes = 64 * 1024;
    private static readonly TimeSpan FlushDelay = TimeSpan.FromSeconds(1);

    private static readonly Regex MapLine = new(
        @"^Map:\s*(?:(?:workshop[/\\])|(?:maps[/\\]))*(?<map>[\w-]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ConnectedToServer = new(
        @"^Connected to \S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ServerSpawn = new(
        @"^Client reached server_spawn\.?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DisconnectLine = new(
        @"^(?:Disconnect(?:ed)?(?:\s*:|\.$)|Shutdown function\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex CompletedMissionLine = new(
        @"^(?:>\s*)?(?:(?<mission>[\w./\\-]+)\s+)?Completed\.\s*Restarting Mission\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex StartedMissionLine = new(
        @"(?:\b(?:Changing mission to|Mission changed to|Loading mission|tf_mvm_popfile)\s+""?(?<mission>[\w./-]+?)""?(?:\.pop)?(?:\s|$|\.))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex MissionChangedLine = new(
        @"(?:Completed\.\s*Restarting Mission\b|(?:\b(?:Changing mission to|Mission changed to|Loading mission|Restarting mission|tf_mvm_popfile)\b)|^sig_mvm_set_credit_team:|^Vote passed\b.*mission)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex MissionAnnouncementLine = new(
        @"^\[MR\]\s*当前任务平均评分",
        RegexOptions.CultureInvariant);
    private static readonly Regex RosterJoinLeave = new(
        @"(?:^.+ left the game \(.+\)$|^Dropped .+ from server \(.+\)$|^.+ joined team .+$|^.+ (?:has )?(?:joined|left) the game\b|^.+ disconnected(?:\s*\(.*\))?$|加入了游戏|断开了连接|离开了游戏|退出了游戏|加入了队伍)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex VanillaConnected = new(
        @"^.+ connected$", RegexOptions.CultureInvariant);
    private static readonly Regex WaveChangedLine = new(
        @"^(?:MVM Wave (?:Complete|Failed|Started)\b|(?:Wave|波次|回合)\s*[\[(]?\s*\d+\s*/\s*\d+\s*[\])]?\s*(?:started|complete|开始|完成)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly StatusParser _parser = new();
    private readonly MemoryStream _line = new();
    private byte[] _bookmark = [];
    private long _offset;
    private bool _skipLine;
    private bool _initialized;
    private DateTimeOffset? _lastInput;

    public IReadOnlyList<StatusSnapshot> Poll(DateTimeOffset now) => PollWithEvents(now).Snapshots;

    public ConsolePollResult PollWithEvents(DateTimeOffset now)
    {
        var observations = new List<ConsoleObservation>();
        if (!File.Exists(logPath))
        {
            ClearPosition();
            _initialized = true;
            return new ConsolePollResult([], ConsoleEventKind.None);
        }

        using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (!_initialized)
        {
            _offset = stream.Length;
            SaveBookmark(stream);
            _skipLine = _bookmark.Length > 0 && _bookmark[^1] != (byte)'\n';
            _initialized = true;
            return new ConsolePollResult([], ConsoleEventKind.None);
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
                PushByte(buffer[i], observations);
        }

        if (_offset != stream.Position)
        {
            _offset = stream.Position;
            SaveBookmark(stream);
        }

        if (_lastInput is { } last && now - last >= FlushDelay)
        {
            if (_parser.Finish() is { } snapshot)
                observations.Add(new(Snapshot: snapshot));
            _lastInput = null;
        }

        return new ConsolePollResult(
            observations.Where(item => item.Snapshot is not null).Select(item => item.Snapshot!).ToList(),
            observations.Aggregate(ConsoleEventKind.None, (events, item) => events | item.Kind),
            observations.LastOrDefault(item => item.CompletedMission is not null)?.CompletedMission,
            observations.LastOrDefault(item => item.StartedMission is not null)?.StartedMission)
        { Observations = observations };
    }

    internal static ConsoleEventKind ClassifyLine(string rawLine, out string? completedMission, out string? startedMission)
    {
        completedMission = null;
        startedMission = null;
        var line = StatusParser.StripTimestamp(rawLine);
        if (line.Length == 0 || line[0] == '#')
            return ConsoleEventKind.None;

        // Ignore player chat lines ("<name> :  <message>") so typed keywords cannot spoof events.
        if (line.Contains(" :  ", StringComparison.Ordinal))
            return ConsoleEventKind.None;

        var mapMatch = MapLine.Match(line);
        if (mapMatch.Success)
        {
            var map = mapMatch.Groups["map"].Value;
            return map.StartsWith("mvm_", StringComparison.OrdinalIgnoreCase)
                ? ConsoleEventKind.MapLoaded
                : ConsoleEventKind.Disconnected;
        }

        if (ServerSpawn.IsMatch(line) || ConnectedToServer.IsMatch(line))
            return ConsoleEventKind.MapLoaded;

        if (DisconnectLine.IsMatch(line))
            return ConsoleEventKind.Disconnected;

        var completedMatch = CompletedMissionLine.Match(line);
        if (completedMatch.Success)
        {
            completedMission = NormalizeMission(completedMatch.Groups["mission"].Value);
            return ConsoleEventKind.MissionChanged;
        }

        var startedMatch = StartedMissionLine.Match(line);
        if (startedMatch.Success)
        {
            startedMission = NormalizeMission(startedMatch.Groups["mission"].Value);
            return ConsoleEventKind.MissionChanged;
        }

        if (MissionChangedLine.IsMatch(line))
            return ConsoleEventKind.MissionChanged;

        if (MissionAnnouncementLine.IsMatch(line))
            return ConsoleEventKind.MissionAnnouncement;

        if (WaveChangedLine.IsMatch(line))
            return ConsoleEventKind.WaveChanged;

        if (RosterJoinLeave.IsMatch(line))
            return ConsoleEventKind.RosterChanged;

        if (VanillaConnected.IsMatch(line) &&
            !line.StartsWith("Connected to ", StringComparison.OrdinalIgnoreCase) &&
            !line.Contains("disconnected", StringComparison.OrdinalIgnoreCase))
            return ConsoleEventKind.RosterChanged;

        return ConsoleEventKind.None;
    }

    private static string? NormalizeMission(string value)
    {
        var trimmed = value.Trim().TrimEnd('.');
        var slash = trimmed.LastIndexOfAny(['/', '\\']);
        if (slash >= 0)
            trimmed = trimmed[(slash + 1)..];
        if (trimmed.EndsWith(".pop", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];
        return trimmed.Length > 0 ? trimmed : null;
    }

    private void PushByte(byte value, List<ConsoleObservation> observations)
    {
        if (value == (byte)'\n')
        {
            if (!_skipLine)
            {
                var text = Encoding.UTF8.GetString(_line.GetBuffer(), 0, (int)_line.Length);
                var statusHeader = _parser.ReadingStatusHeader;
                if (_parser.PushLine(text) is { } snapshot)
                    observations.Add(new(Snapshot: snapshot));
                var kind = ClassifyLine(text, out var completed, out var started);
                var line = StatusParser.StripTimestamp(text);
                if (kind != ConsoleEventKind.None && !(statusHeader && MapLine.IsMatch(line)))
                    observations.Add(new(kind, CompletedMission: completed, StartedMission: started,
                        Completed: kind == ConsoleEventKind.MissionChanged && CompletedMissionLine.IsMatch(line)));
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
