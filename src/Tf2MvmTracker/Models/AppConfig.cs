namespace Tf2MvmTracker.Models;

public enum ThemeMode { System, Dark, Light }

public sealed record AppConfig
{
    public const string DefaultRedAlertTitle = "[高危预警 · 红] MvM 对局发现高危队友";
    public const string DefaultRedAlertBody = "玩家 {player}（{level}·{source}）已进入当前对局！原因：{reason}";
    public const string DefaultOrangeAlertTitle = "[风险提醒 · 橙] MvM 对局发现风险队友";
    public const string DefaultOrangeAlertBody = "玩家 {player}（{level}·{source}）正在当前对局，请注意配合。原因：{reason}";

    public string TfPath { get; init; } = "";
    public long? SteamIdOverride { get; init; }
    public string Hotkey { get; init; } = "INS";
    public bool EnableRcon { get; init; }
    public int PollSeconds { get; init; } = 20;
    public int RconPort { get; init; }
    public string ProtectedRconPassword { get; init; } = "";
    public bool SetupCompleted { get; init; }
    public bool StartWithWindows { get; init; } = false;
    public ThemeMode Theme { get; init; } = ThemeMode.System;
    public bool AutoCheckUpdates { get; init; } = true;
    public string SkippedUpdateVersion { get; init; } = "";
    public bool EnableRiskAlerts { get; init; } = true;
    public bool EnableAlertSound { get; init; } = true;
    public double AlertSoundVolume { get; init; } = 0.85;
    public bool LocalRatingOverridesCloudAlert { get; init; }
    public string RedAlertTitle { get; init; } = DefaultRedAlertTitle;
    public string RedAlertBody { get; init; } = DefaultRedAlertBody;
    public string OrangeAlertTitle { get; init; } = DefaultOrangeAlertTitle;
    public string OrangeAlertBody { get; init; } = DefaultOrangeAlertBody;
    public string RedAlertSound { get; init; } = "tf2:mvm_warning";
    public string OrangeAlertSound { get; init; } = "tf2:mvm_bomb_warning";
    public bool EnableCloudTierSync { get; init; }
    public string CloudServerUrl { get; init; } = "";
    public string ProtectedCloudApiToken { get; init; } = "";
}
