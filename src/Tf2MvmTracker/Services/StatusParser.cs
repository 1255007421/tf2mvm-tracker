using System.Text.RegularExpressions;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Services;

public sealed class StatusParser
{
    private static readonly Regex Timestamp = new(
        @"^\uFEFF?\s*(?:\[[\d /:.-]{1,35}\]|(?:(?:\d{1,4}[-/.]\d{1,2}[-/.]\d{1,4}|\d{1,2}/\d{1,2})\s+(?:-\s+)?)?\d{1,2}:\d{2}:\d{2}(?:\.\d+)?(?:\s*[:>|-])?|\d+\.\d+\s*:)\s*",
        RegexOptions.CultureInvariant);
    private static readonly Regex MapName = new(@"^[\w-]+", RegexOptions.CultureInvariant);
    private static readonly Regex MapLocation = new(
        @"^(?:(?:workshop[/\\])|(?:maps[/\\]))*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PublicIp = new(
        @"\(public\s+ip(?:\s+from\s+steam)?\s*:\s*(?<ip>[^\s)]+)\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Header = new(
        @"^#\s*userid\s+(?:slot\s+)?name\s+(?:uniqueid|steamid)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PlayerRow = new(
        @"^#\s*\d+(?:\s+\d+)?\s+""(?<nickname>.*)""\s+(?:\[U:1:(?<account>\d+)\]|STEAM_[01]:(?<parity>[01]):(?<number>\d+))\s+(?:\d+:)+\d+\s+\d+\s+\d+\s+\w+(?:\s+.*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex OtherRow = new(@"^#\s*\d+\s", RegexOptions.CultureInvariant);

    private string? _hostname;
    private string? _address;
    private string? _publicIp;
    private string? _serverSteamId;
    private string? _map;
    private bool _rosterStarted;
    private readonly Dictionary<long, StatusPlayer> _players = new();

    internal bool ReadingStatusHeader => _hostname is not null && !_rosterStarted;

    internal static string StripTimestamp(string rawLine) => Timestamp.Replace(rawLine, "", 1).Trim();

    public static StatusSnapshot? Parse(string text)
    {
        var parser = new StatusParser();
        using var reader = new StringReader(text);
        StatusSnapshot? snapshot = null;
        while (reader.ReadLine() is { } line)
            snapshot = parser.PushLine(line) ?? snapshot;
        return parser.Finish() ?? snapshot;
    }

    public StatusSnapshot? PushLine(string rawLine)
    {
        var line = StripTimestamp(rawLine);
        var separator = line.IndexOf(':');
        var field = separator < 0 ? "" : line[..separator].Trim().ToLowerInvariant();

        if (field == "hostname")
        {
            var previous = Finish();
            _hostname = line[(separator + 1)..].Trim();
            return previous;
        }

        if (_hostname is null)
            return null;

        if (_rosterStarted)
        {
            if (!OtherRow.IsMatch(line))
                return Finish();

            var row = PlayerRow.Match(line);
            if (!row.Success)
                return null;

            var nickname = row.Groups["nickname"].Value;
            var account = row.Groups["account"];
            var steamId = account.Success ? SteamIdentity.FromAccountId(account.Value) :
                SteamIdentity.FromSteam2AccountNumber(row.Groups["number"].Value, row.Groups["parity"].Value == "1");
            if (steamId is { } id && !nickname.Equals("SourceTV", StringComparison.OrdinalIgnoreCase))
            {
                _players[id] = new StatusPlayer(id, nickname);
            }

            return null;
        }

        switch (field)
        {
            case "udp/ip":
            case "ip":
                var value = line[(separator + 1)..];
                _address = FirstToken(value);
                var pub = PublicIp.Match(value);
                if (pub.Success)
                    _publicIp = pub.Groups["ip"].Value;
                break;
            case "steamid":
                _serverSteamId = FirstToken(line[(separator + 1)..]);
                break;
            case "map":
                _map = MapName.Match(MapLocation.Replace(line[(separator + 1)..].TrimStart(), "")).Value;
                break;
            default:
                _rosterStarted = Header.IsMatch(line);
                break;
        }

        return null;
    }

    public StatusSnapshot? Finish()
    {
        StatusSnapshot? snapshot = null;
        if (_rosterStarted && !string.IsNullOrWhiteSpace(_hostname) && !string.IsNullOrWhiteSpace(_map))
        {
            var address = IsUsableAddress(_address)
                ? _address!
                : _serverSteamId is { Length: > 0 } ? _serverSteamId
                : IsUsableAddress(_publicIp) ? _publicIp!
                : _address ?? "";
            snapshot = new StatusSnapshot(_hostname, address, _map.ToLowerInvariant(), _players.Values.ToArray());
        }

        _hostname = _address = _publicIp = _serverSteamId = _map = null;
        _rosterStarted = false;
        _players.Clear();
        return snapshot;
    }

    private static bool IsUsableAddress(string? value) =>
        value is { Length: > 0 } &&
        !value.StartsWith("loopback", StringComparison.OrdinalIgnoreCase) &&
        !value.StartsWith("0.0.0.0", StringComparison.Ordinal) &&
        !value.Contains('?');

    private static string FirstToken(string value)
    {
        var trimmed = value.AsSpan().TrimStart();
        var end = trimmed.IndexOfAny(' ', '\t');
        return (end < 0 ? trimmed : trimmed[..end]).ToString();
    }
}
