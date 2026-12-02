namespace Tf2MvmTracker.Models;

public sealed record StatusPlayer(long SteamId64, string Nickname);

public sealed record StatusSnapshot(
    string Hostname, string Address, string Map, IReadOnlyList<StatusPlayer> Players)
{
    public IReadOnlyList<string> ServerAliases { get; init; } = [];
    public bool IsMvm => Map.StartsWith("mvm_", StringComparison.OrdinalIgnoreCase);
}
