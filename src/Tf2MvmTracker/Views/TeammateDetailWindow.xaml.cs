using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using Tf2MvmTracker.Models;
using Tf2MvmTracker.Services;

namespace Tf2MvmTracker.Views;

public partial class TeammateDetailWindow : Window
{
    private readonly TeammateRecord _player;
    private readonly StorageService _storage;
    private readonly Func<Window, TeammateRecord, bool>? _rate;

    internal bool PlayerDeleted { get; private set; }
    internal event Action? PlayerChanged;

    internal TeammateDetailWindow(TeammateRecord player, StorageService storage, Func<Window, TeammateRecord, bool>? rate = null)
    {
        InitializeComponent();
        WindowTheme.Apply(this);
        FitToWorkArea();
        _player = player;
        _storage = storage;
        _rate = rate;
        EditRatingButton.Visibility = rate is null ? Visibility.Collapsed : Visibility.Visible;

        Title = $"队友详情 · {player.Nickname}";
        NicknameText.Text = player.Nickname;
        NicknameText.ToolTip = player.Nickname;
        FriendBadge.Visibility = player.IsFriend ? Visibility.Visible : Visibility.Collapsed;
        SteamIdText.Text = $"SteamID64: {player.SteamId64.ToString(CultureInfo.InvariantCulture)}";
        ShowRating(player.Rating);

        var encounters = storage.ReadEncounters(player.SteamId64);
        DeletePlayerButton.IsEnabled = encounters.Count > 0 || player.MatchCount > 0;
        MapCountText.Text = $"{Math.Max(player.MatchCount, encounters.Count)} 张地图";
        EncountersGrid.ItemsSource = encounters;
        EmptyHistoryText.Visibility = encounters.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var firstSeen = encounters.Count > 0 ? encounters.Min(e => e.StartedLocal) : player.FirstSeenLocal;
        var lastSeen = encounters.Count > 0 ? encounters.Max(e => e.LastSeenLocal) : player.LastSeenLocal;
        StatusText.Text = encounters.Count > 0
            ? $"首次遇到 {firstSeen:yyyy-MM-dd HH:mm} · 最近 {lastSeen:yyyy-MM-dd HH:mm}"
            : player.FirstSeen == DateTimeOffset.MinValue ? "暂无该队友的本地对局记录。" :
                $"首次记录 {firstSeen:yyyy-MM-dd HH:mm} · 尚未计入历史地图数";
    }

    private void ShowRating(PlayerRatingSummary? rating)
    {
        PlayerTierBadge.Tag = rating?.DisplayTier ?? PlayerTier.None;
        PlayerTierBadge.Content = rating?.DisplayTierLabel;
        PlayerTierBadge.ToolTip = rating?.TierTooltip;
        RatingReasonText.Text = rating?.EffectiveReason ?? "";
        RatingReasonText.ToolTip = rating?.TierTooltip;
        RatingReasonText.Visibility = string.IsNullOrWhiteSpace(RatingReasonText.Text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void EditRating(object sender, RoutedEventArgs e)
    {
        if (_rate?.Invoke(this, _player) == true)
        {
            ShowRating(_storage.ReadRatingMap([_player.SteamId64]).GetValueOrDefault(_player.SteamId64));
            StatusText.Text = "已更新队友评价。";
            StatusText.SetResourceReference(TextBlock.ForegroundProperty, "Success");
        }
    }

    private void FitToWorkArea()
    {
        var workArea = SystemParameters.WorkArea;
        if (workArea.Height > 0)
        {
            MaxHeight = Math.Max(MinHeight, workArea.Height - 28);
            if (Height > MaxHeight)
                Height = MaxHeight;
        }

        if (workArea.Width > 0 && Width > workArea.Width - 28)
            Width = Math.Max(MinWidth, workArea.Width - 28);
    }

    private void OpenWeb(object sender, RoutedEventArgs e) => OpenUrl(_player.ProfileUrl, "无法在浏览器打开主页。");
    private void OpenSteam(object sender, RoutedEventArgs e) => OpenUrl(_player.SteamUrl, "无法通过 Steam 打开主页。");

    private void OpenUrl(string url, string errorTitle)
    {
        try { using var process = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(this, $"{errorTitle}\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CopyProfile(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_player.ProfileUrl);
            StatusText.Text = "已复制 Steam 主页链接。";
            StatusText.SetResourceReference(TextBlock.ForegroundProperty, "Success");
        }
        catch (ExternalException ex)
        {
            MessageBox.Show(this, $"无法写入剪贴板。\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void DeletePlayer(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(this,
            $"确定删除「{_player.Nickname}」的所有地图与任务记录吗？此操作无法撤销。",
            "删除队友记录", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes)
            return;

        try
        {
            _storage.DeletePlayer(_player.SteamId64);
            PlayerDeleted = true;
            PlayerChanged?.Invoke();
            DialogResult = true;
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            MessageBox.Show(this, $"无法删除队友记录。\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
