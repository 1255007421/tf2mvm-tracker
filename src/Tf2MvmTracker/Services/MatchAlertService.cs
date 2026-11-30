using System.Globalization;
using System.Text.RegularExpressions;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Services;

internal sealed record AlertTemplateContext(string Player, long SteamId64, PlayerTier Tier, string? Reason,
    string Source, string Map);
internal sealed record RiskNotification(string Title, string Message, PlayerTier Tier);
internal sealed record MatchAlertBatch(IReadOnlyList<RiskNotification> Notifications, PlayerTier SoundTier);

internal sealed partial class MatchAlertService
{
    private (string Server, string Map, DateTimeOffset StartedAt)? _match;
    private readonly HashSet<long> _notified = [];

    [GeneratedRegex(@"\{(?:player|steamid|level|reason|source|map)\}", RegexOptions.CultureInvariant)]
    private static partial Regex Variables();

    public static string FormatTemplate(string template, AlertTemplateContext ctx) =>
        Variables().Replace(template, match => match.Value switch
        {
            "{player}" => ctx.Player,
            "{steamid}" => ctx.SteamId64.ToString(CultureInfo.InvariantCulture),
            "{level}" => PlayerTierHelper.FullLabel(ctx.Tier),
            "{reason}" => PlayerTierHelper.ReasonOrDefault(ctx.Reason),
            "{source}" => ctx.Source,
            _ => ctx.Map
        });

    public MatchAlertBatch Evaluate(CurrentMatch? match, IReadOnlyDictionary<long, PlayerRatingSummary> ratings, AppConfig config)
    {
        var key = match is null ? ((string, string, DateTimeOffset)?)null :
            (match.ServerKey.ToUpperInvariant(), match.Map.ToUpperInvariant(), match.StartedAt);
        if (_match != key)
        {
            _match = key;
            _notified.Clear();
        }
        if (match is null || !config.EnableRiskAlerts)
            return new([], PlayerTier.None);

        var alerts = new List<AlertTemplateContext>();
        foreach (var player in match.Players)
        {
            if (!ratings.TryGetValue(player.SteamId64, out var rating) ||
                PlayerTierHelper.ResolveAlertTier(rating.Local, rating.Cloud, config.LocalRatingOverridesCloudAlert) is not { } alert ||
                !_notified.Add(player.SteamId64))
                continue;
            var name = string.IsNullOrWhiteSpace(player.Nickname) ?
                player.SteamId64.ToString(CultureInfo.InvariantCulture) : player.Nickname;
            alerts.Add(new(name, player.SteamId64, alert.Tier, alert.Reason, alert.Source, match.Map));
        }
        if (alerts.Count == 0)
            return new([], PlayerTier.None);
        var ordered = alerts.OrderByDescending(alert => PlayerTierHelper.RiskPriority(alert.Tier)).ToList();
        var highest = ordered[0];
        if (ordered.Count < 3)
            return new(ordered.Select(ctx => CreateNotification(config, ctx)).ToList(), highest.Tier);

        var title = CreateNotification(config, highest).Title;
        var details = ordered.Select(alert =>
            $"{alert.Player}（{PlayerTierHelper.ShortLabel(alert.Tier)}·{alert.Source}）{PlayerTierHelper.ReasonOrDefault(alert.Reason)}");
        return new([new RiskNotification(title, $"{ordered.Count} 位风险队友\n" + string.Join("\n", details), highest.Tier)], highest.Tier);
    }

    public static RiskNotification CreateNotification(AppConfig config, AlertTemplateContext ctx)
    {
        var red = ctx.Tier == PlayerTier.Red;
        var title = red ? config.RedAlertTitle : config.OrangeAlertTitle;
        var body = red ? config.RedAlertBody : config.OrangeAlertBody;
        return new(FormatTemplate(title ?? (red ? AppConfig.DefaultRedAlertTitle : AppConfig.DefaultOrangeAlertTitle), ctx),
            FormatTemplate(body ?? (red ? AppConfig.DefaultRedAlertBody : AppConfig.DefaultOrangeAlertBody), ctx), ctx.Tier);
    }
}
