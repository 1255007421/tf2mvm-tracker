using System.Globalization;
using System.Text.Json.Serialization;

namespace Tf2MvmCloudAdmin;

[Flags]
public enum Role { None = 0, Creator = 1, Owner = 2, Admin = 4, Evaluator = 8 }
public enum Tier { Red, Orange, Yellow, Green, Reliable }
public enum Direction { Positive, Negative }

public sealed record Weights(double CreatorWeight = 3, double OwnerWeight = 3,
    double AdminWeight = 2, double EvaluatorWeight = 1, double RedThreshold = 8,
    double OrangeThreshold = 5, double YellowThreshold = 2, double ReliableThreshold = 12)
{
    public double Maximum(Role roles) => Roles.List(roles).Select(Weight).DefaultIfEmpty().Max();

    private double Weight(Role role) => role switch
    {
        Role.Creator => CreatorWeight,
        Role.Owner => OwnerWeight,
        Role.Admin => AdminWeight,
        Role.Evaluator => EvaluatorWeight,
        _ => 0
    };

    public bool IsValid() =>
        new[] { CreatorWeight, OwnerWeight, AdminWeight, EvaluatorWeight }
            .All(value => value is >= 0.5 and <= 10 && value * 2 % 1 == 0) &&
        double.IsFinite(RedThreshold) && RedThreshold > OrangeThreshold &&
        OrangeThreshold > YellowThreshold && YellowThreshold > 0 &&
        double.IsFinite(ReliableThreshold) && ReliableThreshold > 0;
}

public static class Roles
{
    public static Role[] List(Role roles) => Enum.GetValues<Role>().Where(role => (roles & role) != 0).ToArray();

    public static Role Parse(Role[]? roles)
    {
        if (roles is null || roles.Any(role => !Enum.IsDefined(role)))
            throw new ApiFailure(400, "请选择有效身份，或传入空数组表示无评价身份。");
        return roles.Aggregate(Role.None, (left, right) => left | right);
    }
}

public sealed record MatchContext(string Map, string Server, long SeenAt);
public sealed record ActiveVote(long AccountId, Role Roles, Direction Direction, string Reason, long UpdatedAt,
    MatchContext? Match = null);
public sealed record Score(Tier Tier, string Reason, double PositiveWeight, double NegativeWeight,
    int VoteCount, int DistinctNegativeMatches, bool ConcentratedSingleMatch)
{
    public double NetScore => PositiveWeight - NegativeWeight;
}

public static class RatingEngine
{
    public static Score? Calculate(IEnumerable<ActiveVote> votes, Weights settings, string pinnedReason = "")
    {
        var weighted = votes.Select(vote => (Vote: vote, Weight: settings.Maximum(vote.Roles))).ToArray();
        if (weighted.Length == 0)
            return null;
        var positive = weighted.Where(item => item.Vote.Direction == Direction.Positive).ToArray();
        var negative = weighted.Where(item => item.Vote.Direction == Direction.Negative).ToArray();
        var positiveWeight = positive.Sum(item => item.Weight);
        var negativeWeight = negative.Sum(item => item.Weight);
        var netNegative = negativeWeight - positiveWeight;
        var positiveVoters = positive.Select(item => item.Vote).ToArray();
        var tier = netNegative switch
        {
            _ when netNegative >= settings.RedThreshold => Tier.Red,
            _ when netNegative >= settings.OrangeThreshold => Tier.Orange,
            _ when netNegative >= settings.YellowThreshold => Tier.Yellow,
            _ when -netNegative >= settings.ReliableThreshold && HasReliableVoters(positiveVoters) => Tier.Reliable,
            _ => Tier.Green
        };
        var distinctMatches = negative.Select(item => MatchKey(item.Vote)).Distinct().Count();
        var sameSide = tier is Tier.Red or Tier.Orange or Tier.Yellow ? negative : positive;
        var reason = string.IsNullOrWhiteSpace(pinnedReason)
            ? string.Join("；", sameSide.OrderByDescending(item => item.Weight)
                .ThenByDescending(item => item.Vote.UpdatedAt).ThenBy(item => item.Vote.AccountId)
                .Select(item => item.Vote.Reason.Trim()).Where(value => value.Length > 0)
                .Distinct(StringComparer.Ordinal).Take(2))
            : pinnedReason;
        return new Score(tier, Input.Text(reason, 180), positiveWeight, negativeWeight, weighted.Length,
            distinctMatches, negative.Length >= 2 && distinctMatches <= 1);
    }

    private static bool HasReliableVoters(ActiveVote[] votes)
    {
        const Role senior = Role.Owner | Role.Creator;
        return votes.Where(vote => (vote.Roles & Role.Admin) != 0).Select(vote => vote.AccountId).Distinct().Count() >= 2 &&
            votes.Any(vote => (vote.Roles & senior) != 0) &&
            votes.Where(vote => (vote.Roles & (senior | Role.Admin)) != 0).Select(vote => vote.AccountId).Distinct().Count() >= 3;
    }

    private static (string Map, string Server, long Bucket) MatchKey(ActiveVote vote) => vote.Match is { } match
        ? (match.Map.ToLowerInvariant(), match.Server.ToLowerInvariant(), match.SeenAt / (4 * 60 * 60 * 1000L))
        : ("", "", vote.UpdatedAt / (24 * 60 * 60 * 1000L));
}

internal static class Input
{
    private const long SteamBase = 76561197960265728;
    public static bool IsSteamId(long id) => id > SteamBase && id <= SteamBase + uint.MaxValue;
    public static string SteamId(long id) => id.ToString(CultureInfo.InvariantCulture);

    public static string Text(string? input, int limit)
    {
        var value = input?.Trim() ?? "";
        if (value.Length <= limit)
            return value;
        return value[..(char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit)].TrimEnd();
    }
}

internal sealed class ApiFailure(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

internal sealed record Credentials(string? Username, string? Password);
internal sealed record SetupRequest(string? Username, string? DisplayName, string? Password);
internal sealed record MemberRequest(string? Username, string? DisplayName, string? Password, Role[]? Roles);
internal sealed record MemberUpdate(string? DisplayName, Role[]? Roles);
internal sealed record DisabledRequest(bool? IsDisabled);
internal sealed record ResetPassword(string? Password);
internal sealed record ChangePassword(string? CurrentPassword, string? Password);
internal sealed record ProfileUpdate(string? DisplayName, string? Username);
internal sealed record SettingsRequest(bool? RequireTokenForSync);
internal sealed record ReasonRequest(string? Reason);
internal sealed record VoteRequest(
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] long SteamId64,
    Direction? Direction, string? Reason, int? ExpiresInDays, string? Nickname, string? Map, string? Mission);
internal sealed record ClientVoteBatchRequest(IReadOnlyList<ClientVoteInput?>? Items);
internal sealed record ClientVoteInput(
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] long SteamId64,
    string? Nickname, Direction? Direction, string? Reason, int? ExpiresInDays);
internal sealed record WeightsRequest(double? CreatorWeight, double? OwnerWeight, double? AdminWeight, double? EvaluatorWeight,
    double? RedThreshold, double? OrangeThreshold, double? YellowThreshold, double? ReliableThreshold)
{
    public Weights Apply(Weights current)
    {
        if (CreatorWeight is null || OwnerWeight is null || AdminWeight is null || EvaluatorWeight is null)
            throw new ApiFailure(400, "请填写四个身份权重。");
        var updated = new Weights(CreatorWeight.Value, OwnerWeight.Value, AdminWeight.Value, EvaluatorWeight.Value,
            RedThreshold ?? current.RedThreshold, OrangeThreshold ?? current.OrangeThreshold,
            YellowThreshold ?? current.YellowThreshold, ReliableThreshold ?? current.ReliableThreshold);
        if (!updated.IsValid())
            throw new ApiFailure(400, "权重必须为 0.5 至 10 之间的 0.5 倍数。阈值须满足红 > 橙 > 黄 > 0，可靠 > 0。");
        return updated;
    }
}

internal sealed record SightingRequest(long ReporterSteamId64, IReadOnlyList<SightingInput?>? Entries);
internal sealed record SightingInput(long SteamId64, string? Nickname, string? Map, string? Mission, string? ServerName,
    DateTimeOffset? SeenAt, string? LocalTier, string? Reason);
internal sealed record TierItem(long SteamId64, string Nickname, Tier Tier, string Reason, double PositiveWeight,
    double NegativeWeight, double NetScore, int VoteCount, DateTime UpdatedAt);
internal sealed record SyncState(long Version, DateTime UpdatedAt, bool RequireTokenForSync);
internal sealed record TierSnapshot(long Version, DateTime UpdatedAt, IReadOnlyList<TierItem> Items);
