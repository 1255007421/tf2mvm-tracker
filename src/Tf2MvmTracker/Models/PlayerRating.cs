namespace Tf2MvmTracker.Models;

public enum PlayerTier { None, Reliable, Green, Yellow, Orange, Red }

public sealed record LocalRating(long SteamId64, string Nickname, PlayerTier Tier, string Reason,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record CloudRating(long SteamId64, string Nickname, PlayerTier Tier, string Reason,
    double PositiveWeight, double NegativeWeight, double NetScore, int VoteCount, DateTimeOffset UpdatedAt);

public sealed record CloudSyncState(long Version, DateTimeOffset? LastSyncedAt, int EntryCount,
    DateTimeOffset? CloudUpdatedAt = null, string? ServerUrl = null, DateTimeOffset? LastCheckedAt = null);

public sealed record PlayerRatingSummary(LocalRating? Local, CloudRating? Cloud)
{
    public PlayerTier DisplayTier => Local?.Tier ?? Cloud?.Tier ?? PlayerTier.None;
    public string DisplayTierLabel => PlayerTierHelper.ShortLabel(DisplayTier);
    public bool HasTier => DisplayTier != PlayerTier.None;
    public string EffectiveReason => Local?.Reason ?? Cloud?.Reason ?? "";
    public string RatingSourceLabel => (Local, Cloud) switch
    {
        (not null, not null) => "本地+云端",
        (not null, null) => "本地",
        (null, not null) => "云端",
        _ => ""
    };
    public DateTimeOffset? RatingUpdatedAt => Local?.UpdatedAt ?? Cloud?.UpdatedAt;
    public string TierTooltip
    {
        get
        {
            var local = Local is { } rating ? $"本地 · {PlayerTierHelper.FullLabel(rating.Tier)}\n{PlayerTierHelper.ReasonOrDefault(rating.Reason)}" : "";
            var cloud = Cloud is { } reference ? "云端 · " + PlayerTierHelper.CloudDetails(reference) : "";
            return string.Join("\n\n", new[] { local, cloud }.Where(text => text.Length > 0));
        }
    }
}

public sealed record PlayerAlertRating(PlayerTier Tier, string Reason, string Source);

public static class PlayerTierHelper
{
    public static bool IsRiskAlertTier(PlayerTier tier) => tier is PlayerTier.Orange or PlayerTier.Red;
    public static bool IsLocalTier(PlayerTier tier) => tier is >= PlayerTier.Green and <= PlayerTier.Red;
    public static int RiskPriority(PlayerTier tier) => tier is >= PlayerTier.Reliable and <= PlayerTier.Red ? (int)tier : 0;

    public static string ShortLabel(PlayerTier tier) => tier switch
    {
        PlayerTier.Red => "红", PlayerTier.Orange => "橙", PlayerTier.Yellow => "黄", PlayerTier.Green => "绿",
        PlayerTier.Reliable => "★ 可靠", _ => ""
    };
    public static string FullLabel(PlayerTier tier) => tier switch
    {
        PlayerTier.Red => "红 · 高危", PlayerTier.Orange => "橙 · 风险", PlayerTier.Yellow => "黄 · 注意",
        PlayerTier.Green => "绿 · 良好", PlayerTier.Reliable => "★ 可靠玩家", _ => "未分级"
    };
    public static string ReasonOrDefault(string? reason) => string.IsNullOrWhiteSpace(reason) ? "未填写原因" : reason;
    public static string CloudDetails(CloudRating rating) =>
        $"{FullLabel(rating.Tier)}\n{ReasonOrDefault(rating.Reason)}\n正向权重 {rating.PositiveWeight:0.##} · 负向权重 {rating.NegativeWeight:0.##} · 净分 {rating.NetScore:0.##} · {rating.VoteCount} 条评价";

    public static PlayerRatingSummary ResolveEffectiveDisplay(LocalRating? local, CloudRating? cloud) => new(local, cloud);

    public static PlayerAlertRating? ResolveAlertTier(LocalRating? local, CloudRating? cloud, bool localOverridesCloud)
    {
        var localPriority = RiskPriority(local?.Tier ?? PlayerTier.None);
        var cloudPriority = RiskPriority(cloud?.Tier ?? PlayerTier.None);
        if ((localOverridesCloud && local is not null) || localPriority > cloudPriority)
            return local is not null && IsRiskAlertTier(local.Tier) ? new(local.Tier, local.Reason, "本地") : null;
        if (cloud is null || !IsRiskAlertTier(cloud.Tier))
            return null;
        if (local is null || localPriority != cloudPriority)
            return new(cloud.Tier, cloud.Reason, "云端");
        var reason = string.Join(" / ", new[] { local.Reason, cloud.Reason }
            .Where(text => !string.IsNullOrWhiteSpace(text)).Distinct(StringComparer.Ordinal));
        return new(cloud.Tier, reason, "本地+云端");
    }
}
