using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Tf2MvmTracker.Models;
using Tf2MvmTracker.Services;

namespace Tf2MvmTracker.Views;

public partial class AlertAndCloudSettingsWindow : Window
{
    private readonly AppConfig _current;
    private readonly AlertSoundPlayer _sounds;
    private readonly Action<RiskNotification> _notify;
    private readonly Func<AppConfig, bool, Task<string>> _sync;
    internal AppConfig SavedConfig { get; private set; }

    internal AlertAndCloudSettingsWindow(AppConfig current, CloudSyncState state, AlertSoundPlayer sounds,
        Action<RiskNotification> notify, Func<AppConfig, bool, Task<string>> sync)
    {
        _current = SavedConfig = current;
        _sounds = sounds;
        _notify = notify;
        _sync = sync;
        InitializeComponent();
        WindowTheme.Apply(this);
        var workArea = SystemParameters.WorkArea;
        if (workArea.Height > 0)
            MaxHeight = Math.Max(MinHeight, workArea.Height - 24);
        EnableAlertsBox.IsChecked = current.EnableRiskAlerts;
        LocalOverridesBox.IsChecked = current.LocalRatingOverridesCloudAlert;
        EnableSoundBox.IsChecked = current.EnableAlertSound;
        VolumeSlider.Value = double.IsFinite(current.AlertSoundVolume) ? Math.Clamp(current.AlertSoundVolume, 0, 1) : 0.85;
        EnableCloudBox.IsChecked = current.EnableCloudTierSync;
        CloudUrlBox.Text = current.CloudServerUrl ?? "";
        AssignTemplates(current);
        RefreshSounds(current.RedAlertSound, current.OrangeAlertSound);
        try { TokenBox.Password = ConfigStore.ReadSecret(current.ProtectedCloudApiToken); }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            Feedback("原访问令牌不可读取，请重新填写。", warning: true);
        }
        var available = AlertSoundPlayer.HasVpk(current.TfPath);
        VpkStatusText.Text = available ? "已找到 TF2 音效包" : "TF2 音效包不可用时播放合成音";
        VpkStatusText.SetResourceReference(TextBlock.ForegroundProperty, available ? "Success" : "Muted");
        CloudStatusText.Text = state.LastSyncedAt is { } synced ?
            $"本地分级库 v{state.Version} · {state.EntryCount} 条 · 最近同步 {synced.LocalDateTime:yyyy-MM-dd HH:mm}" :
            "本地尚无云端分级快照。";
    }

    private void AssignTemplates(AppConfig config)
    {
        RedTitleBox.Text = config.RedAlertTitle ?? AppConfig.DefaultRedAlertTitle;
        RedBodyBox.Text = config.RedAlertBody ?? AppConfig.DefaultRedAlertBody;
        OrangeTitleBox.Text = config.OrangeAlertTitle ?? AppConfig.DefaultOrangeAlertTitle;
        OrangeBodyBox.Text = config.OrangeAlertBody ?? AppConfig.DefaultOrangeAlertBody;
    }

    private void RestoreTemplates(object sender, RoutedEventArgs e) => AssignTemplates(new AppConfig());

    private void RefreshSounds(string? red, string? orange)
    {
        var choices = _sounds.ReadChoices();
        RedSoundBox.ItemsSource = OrangeSoundBox.ItemsSource = choices;
        RedSoundBox.SelectedValue = choices.Any(choice => choice.Key == red) ? red : "tf2:mvm_warning";
        OrangeSoundBox.SelectedValue = choices.Any(choice => choice.Key == orange) ? orange : "tf2:mvm_bomb_warning";
    }

    private void ImportSound(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Title = "选择自定义音效", Filter = "WAV 或 MP3 音频|*.wav;*.mp3" };
        if (picker.ShowDialog(this) != true)
            return;
        try
        {
            _sounds.ImportSound(picker.FileName);
            RefreshSounds((string?)RedSoundBox.SelectedValue, (string?)OrangeSoundBox.SelectedValue);
            Feedback("已添加音效，可在红级或橙级下拉框中选择。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Feedback($"无法导入音效。{ex.Message}", warning: true);
        }
    }

    private async void PreviewRed(object sender, RoutedEventArgs e) => await PlayAsync(PlayerTier.Red);
    private async void PreviewOrange(object sender, RoutedEventArgs e) => await PlayAsync(PlayerTier.Orange);
    private async void TestRed(object sender, RoutedEventArgs e) => await TestAsync(PlayerTier.Red);
    private async void TestOrange(object sender, RoutedEventArgs e) => await TestAsync(PlayerTier.Orange);

    private async Task TestAsync(PlayerTier tier)
    {
        var config = ReadControls();
        var context = new AlertTemplateContext("示例队友", SteamIdentity.BaseId + 1, tier, "测试预警文案", "本地", "mvm_decoy");
        _notify(MatchAlertService.CreateNotification(config, context));
        Feedback("已发送测试预警。");
        if (config.EnableAlertSound)
            await PlayAsync(tier);
    }

    private Task PlayAsync(PlayerTier tier) => _sounds.PlayAsync(
        (string?)(tier == PlayerTier.Red ? RedSoundBox.SelectedValue : OrangeSoundBox.SelectedValue),
        tier, _current.TfPath, VolumeSlider.Value);

    private async void CheckCloud(object sender, RoutedEventArgs e)
    {
        if (!CloudTierSyncService.TryNormalizeServerUrl(CloudUrlBox.Text, out _))
        {
            Feedback("请填写有效的 HTTP 或 HTTPS 云端服务地址。", warning: true);
            return;
        }
        CheckCloudButton.IsEnabled = CloudUrlBox.IsEnabled = SaveButton.IsEnabled = false;
        CloudStatusText.Text = "正在检查云端分级…";
        try
        {
            var token = TokenBox.Password.Trim();
            var preview = ReadControls();
            if (!token.Any(char.IsControl))
                preview = preview with { ProtectedCloudApiToken = ConfigStore.ProtectSecret(token) };
            CloudStatusText.Text = await _sync(preview, true);
        }
        finally { CheckCloudButton.IsEnabled = CloudUrlBox.IsEnabled = SaveButton.IsEnabled = true; }
    }

    private void SaveSettings(object sender, RoutedEventArgs e)
    {
        var config = ReadControls();
        if ((config.EnableCloudTierSync || config.CloudServerUrl.Length > 0) &&
            !CloudTierSyncService.TryNormalizeServerUrl(config.CloudServerUrl, out _))
        {
            Feedback("请填写有效的 HTTP 或 HTTPS 云端服务地址。", warning: true);
            CloudUrlBox.Focus();
            return;
        }
        var token = TokenBox.Password.Trim();
        if (token.Any(char.IsControl))
        {
            Feedback("访问令牌不能包含控制字符。", warning: true);
            return;
        }
        try
        {
            SavedConfig = config with { ProtectedCloudApiToken = ConfigStore.ProtectSecret(token) };
            DialogResult = true;
        }
        catch (CryptographicException)
        {
            Feedback("无法加密保存访问令牌。", warning: true);
        }
    }

    private AppConfig ReadControls() => _current with
    {
        EnableRiskAlerts = EnableAlertsBox.IsChecked == true,
        LocalRatingOverridesCloudAlert = LocalOverridesBox.IsChecked == true,
        EnableAlertSound = EnableSoundBox.IsChecked == true,
        AlertSoundVolume = VolumeSlider.Value,
        RedAlertTitle = ReadTemplate(RedTitleBox, AppConfig.DefaultRedAlertTitle),
        RedAlertBody = ReadTemplate(RedBodyBox, AppConfig.DefaultRedAlertBody),
        OrangeAlertTitle = ReadTemplate(OrangeTitleBox, AppConfig.DefaultOrangeAlertTitle),
        OrangeAlertBody = ReadTemplate(OrangeBodyBox, AppConfig.DefaultOrangeAlertBody),
        RedAlertSound = (string?)RedSoundBox.SelectedValue ?? "tf2:mvm_warning",
        OrangeAlertSound = (string?)OrangeSoundBox.SelectedValue ?? "tf2:mvm_bomb_warning",
        EnableCloudTierSync = EnableCloudBox.IsChecked == true,
        CloudServerUrl = CloudUrlBox.Text.Trim()
    };

    private static string ReadTemplate(TextBox box, string fallback) => string.IsNullOrWhiteSpace(box.Text) ? fallback : box.Text.Trim();

    private void Feedback(string text, bool warning = false)
    {
        FeedbackText.Text = text;
        FeedbackText.SetResourceReference(TextBlock.ForegroundProperty, warning ? "Warning" : "Muted");
    }
}
