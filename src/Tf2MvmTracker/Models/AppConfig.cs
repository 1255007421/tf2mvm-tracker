namespace Tf2MvmTracker.Models;

public sealed record AppConfig
{
    public string TfPath { get; init; } = "";
    public long? SteamIdOverride { get; init; }
    public string Hotkey { get; init; } = "INS";
    public bool EnableRcon { get; init; }
    public int PollSeconds { get; init; } = 20;
    public int RconPort { get; init; }
    public string ProtectedRconPassword { get; init; } = "";
    public bool SetupCompleted { get; init; }
    public bool StartWithWindows { get; init; } = false;
}
