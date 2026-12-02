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
    private static readonly Regex MapCoordinates = new(@"\s+at:\s", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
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
    private bool _hasRosterHeader;
    private readonly HashSet<string> _serverKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, StatusPlayer> _players = new();

    internal bool ReadingStatusHeader => _hostname is not null && !_hasRosterHeader;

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

    public StatusSnapshot? PushLine(string rawLine) => PushLine(rawLine, out _);

    internal StatusSnapshot? PushLine(string rawLine, out bool statusMap)
    {
        statusMap = false;
        var line = StripTimestamp(rawLine);
        var separator = line.IndexOf(':');
        var field = separator < 0 ? "" : line[..separator].Trim().ToLowerInvariant();

        switch (field)
        {
            case "hostname":
                var previous = _hostname is null ? null : Finish();
                _hostname = line[(separator + 1)..].Trim();
                return previous;
            case "udp/ip":
            case "ip":
                var value = line[(separator + 1)..];
                var address = FirstToken(value);
                if (ServerIdentity.IsAddress(address))
                {
                    _serverKeys.Add(address);
                    _address = address;
                }
                else
                    _address ??= address;
                var pub = PublicIp.Match(value);
                if (pub.Success && ServerIdentity.IsAddress(pub.Groups["ip"].Value))
                {
                    _publicIp = pub.Groups["ip"].Value;
                    _serverKeys.Add(_publicIp);
                }
                return null;
            case "steamid":
                var steamKey = FirstToken(line[(separator + 1)..]);
                if (ServerIdentity.IsSteamId(steamKey))
                {
                    _serverSteamId = steamKey;
                    _serverKeys.Add(steamKey);
                }
                return null;
            case "map":
                // The standalone "Map: ..." event has no field padding or status coordinates.
                statusMap = separator > field.Length || MapCoordinates.IsMatch(line) ||
                    (_map is null && line.StartsWith("map:", StringComparison.Ordinal) &&
                        (ReadingStatusHeader || _hasRosterHeader || _players.Count > 0 || _serverKeys.Count > 0));
                if (!statusMap)
                    return Finish();
                _map = MapName.Match(MapLocation.Replace(line[(separator + 1)..].TrimStart(), "")).Value;
                return null;
            case "version":
            case "account":
            case "tags":
            case "sourcetv":
            case "players":
            case "edicts":
                return null;
        }

        if (Header.IsMatch(line))
        {
            _hasRosterHeader = true;
            return null;
        }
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
            _players[id] = new StatusPlayer(id, nickname);

        return null;
    }

    public StatusSnapshot? Finish()
    {
        StatusSnapshot? snapshot = null;
        if ((_hasRosterHeader || _players.Count > 0) && !string.IsNullOrWhiteSpace(_hostname) && !string.IsNullOrWhiteSpace(_map))
        {
            var address = _address is not null && _serverKeys.Contains(_address)
                ? _address : _serverSteamId ?? _publicIp ?? _address ?? "";
            snapshot = new StatusSnapshot(_hostname, address, _map.ToLowerInvariant(), _players.Values.ToArray())
                { ServerAliases = _serverKeys.ToArray() };
        }

        _hostname = _address = _publicIp = _serverSteamId = _map = null;
        _hasRosterHeader = false;
        _serverKeys.Clear();
        _players.Clear();
        return snapshot;
    }

    private static string FirstToken(string value)
    {
        var trimmed = value.AsSpan().TrimStart();
        var end = trimmed.IndexOfAny(' ', '\t');
        return (end < 0 ? trimmed : trimmed[..end]).ToString();
    }
}
