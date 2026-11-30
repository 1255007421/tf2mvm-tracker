using System.Globalization;

namespace Tf2MvmTracker.Services;

public sealed class SteamFriendsReader
{
    private static readonly IReadOnlySet<long> Empty = new HashSet<long>();
    private readonly object _gate = new();
    private string? _cachedPath;
    private long? _cachedOwnId;
    private DateTime _cachedWriteUtc;
    private long _cachedLength = -1;
    private IReadOnlySet<long> _cachedFriends = Empty;

    public IReadOnlySet<long> ReadFriends(string? steamPath, long? ownSteamId64)
    {
        if (string.IsNullOrWhiteSpace(steamPath) || ownSteamId64 is not { } ownId || ownId < SteamIdentity.BaseId)
            return Empty;

        var accountId = unchecked((uint)(ownId - SteamIdentity.BaseId));
        var configPath = Path.Combine(steamPath, "userdata",
            accountId.ToString(CultureInfo.InvariantCulture), "config", "localconfig.vdf");

        lock (_gate)
        {
            var info = new FileInfo(configPath);
            if (!info.Exists)
            {
                _cachedPath = configPath;
                _cachedOwnId = ownId;
                _cachedWriteUtc = default;
                _cachedLength = -1;
                _cachedFriends = Empty;
                return Empty;
            }

            if (string.Equals(_cachedPath, configPath, StringComparison.OrdinalIgnoreCase) &&
                _cachedOwnId == ownId &&
                _cachedWriteUtc == info.LastWriteTimeUtc &&
                _cachedLength == info.Length)
            {
                return _cachedFriends;
            }

            if (TryReadFromLocalConfig(configPath, ownId, out var parsed))
            {
                _cachedPath = configPath;
                _cachedOwnId = ownId;
                _cachedWriteUtc = info.LastWriteTimeUtc;
                _cachedLength = info.Length;
                _cachedFriends = parsed;
                return parsed;
            }

            return string.Equals(_cachedPath, configPath, StringComparison.OrdinalIgnoreCase) && _cachedOwnId == ownId
                ? _cachedFriends
                : Empty;
        }
    }

    public static IReadOnlySet<long> ReadFromLocalConfig(string localConfigPath, long? ownSteamId64 = null) =>
        TryReadFromLocalConfig(localConfigPath, ownSteamId64, out var friends) ? friends : Empty;

    private static bool TryReadFromLocalConfig(string localConfigPath, long? ownSteamId64, out IReadOnlySet<long> friends)
    {
        try
        {
            var root = SteamVdf.Read(localConfigPath);
            var friendsNode = root.Child("UserLocalConfigStore")?.Child("friends") ?? root.Child("friends");
            if (friendsNode is null)
            {
                friends = Empty;
                return true;
            }

            var set = new HashSet<long>();
            foreach (var (key, _) in friendsNode.Children)
            {
                if (SteamIdentity.FromAccountId(key) is { } steamId64 && steamId64 != ownSteamId64)
                    set.Add(steamId64);
            }

            friends = set;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            friends = Empty;
            return false;
        }
    }
}
