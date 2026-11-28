using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using Tf2MvmTracker.Models;
using Tf2MvmTracker.Services;

namespace Tf2MvmTracker.Views;

public partial class SetupWizardWindow : Window
{
    private readonly ConfigStore _store;
    private int _port;
    private string _password = "";

    internal SetupWizardWindow(AppConfig current, SteamEnvironment detected, ConfigStore store)
    {
        InitializeComponent();
        WindowTheme.Apply(this);
        FitToWorkArea();
        _store = store;
        SavedConfig = current;
        TfPathBox.Text = string.IsNullOrWhiteSpace(current.TfPath) ? detected.TfPath : current.TfPath;
        SteamIdBox.Text = current.SteamIdOverride?.ToString(CultureInfo.InvariantCulture) ?? "";
        ApplyDetectedSteamId(detected.SteamId64);
        PollSecondsBox.Text = Math.Clamp(current.PollSeconds, 10, 120).ToString(CultureInfo.InvariantCulture);
        HotkeyBox.ItemsSource = LaunchOptionsGenerator.Hotkeys;
        HotkeyBox.SelectedItem = LaunchOptionsGenerator.Hotkeys.Contains(current.Hotkey) ? current.Hotkey : "INS";
        _port = current.RconPort;
        try { _password = ConfigStore.ReadPassword(current); }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            SetFeedback("原密码不可读取。保存后请更新 Steam 启动选项。", FeedbackTone.Warning);
        }
        EnableRconBox.IsChecked = !current.SetupCompleted || current.EnableRcon;
        RefreshOptions();
    }

    private enum FeedbackTone
    {
        Neutral,
        Success,
        Warning,
        Error
    }

    internal AppConfig SavedConfig { get; private set; }
    private string Hotkey => (string?)HotkeyBox.SelectedItem ?? "INS";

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

    private void ApplyDetectedSteamId(long? steamId)
    {
        if (steamId is { } id)
        {
            DetectedSteamIdText.Text = $"已自动识别 · {id}";
            DetectedSteamIdText.Foreground = (Brush)FindResource("Success");
            DetectedSteamIdBadge.Background = (Brush)FindResource("SuccessSoft");
            DetectedSteamIdBadge.BorderBrush = (Brush)FindResource("SuccessBorder");
        }
        else
        {
            DetectedSteamIdText.Text = "暂未识别 Steam 账号";
            DetectedSteamIdText.Foreground = (Brush)FindResource("Warning");
            DetectedSteamIdBadge.Background = (Brush)FindResource("WarningSoft");
            DetectedSteamIdBadge.BorderBrush = (Brush)FindResource("WarningBorder");
        }
    }

    private void SetFeedback(string message, FeedbackTone tone = FeedbackTone.Neutral)
    {
        Feedback.Text = message;
        Feedback.Foreground = (Brush)FindResource(tone switch
        {
            FeedbackTone.Success => "Success",
            FeedbackTone.Warning => "Warning",
            FeedbackTone.Error => "Danger",
            _ => "Muted"
        });
    }

    private void Browse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择 TF2 的 tf 文件夹" };
        if (Directory.Exists(TfPathBox.Text))
            dialog.InitialDirectory = TfPathBox.Text;
        if (dialog.ShowDialog(this) == true)
            TfPathBox.Text = dialog.FolderName;
    }

    private void OptionsChanged(object sender, RoutedEventArgs e)
    {
        if (LaunchOptionsBox is not null && RegenerateButton is not null)
            RefreshOptions();
    }

    private void Regenerate(object sender, RoutedEventArgs e)
    {
        if (RefreshOptions(regenerate: true))
            SetFeedback($"已更换新端口（{_port}）和随机密码。点击「保存配置」将自动更新 mvm_logger.cfg（无需再改 Steam 启动项）。", FeedbackTone.Success);
    }

    private bool RefreshOptions(bool regenerate = false)
    {
        var enabled = EnableRconBox.IsChecked == true;
        RegenerateButton.IsEnabled = enabled;
        PollSecondsBox.IsEnabled = enabled;
        if (enabled && (regenerate || _port is < 1 or > 65535 || _password.Length == 0))
        {
            try { (_port, _password) = LaunchOptionsGenerator.NewCredentials(); }
            catch (SocketException)
            {
                LaunchOptionsBox.Clear();
                SetFeedback("无法分配本机端口。可重试或暂用游戏内热键。", FeedbackTone.Error);
                return false;
            }
        }

        LaunchOptionsBox.Text = LaunchOptionsGenerator.Build(_port, _password, enabled);
        return true;
    }

    private void CopyLaunchOptions(object sender, RoutedEventArgs e)
    {
        if (LaunchOptionsBox.Text.Length > 0)
            Copy(LaunchOptionsBox.Text, "启动选项已复制到剪贴板。");
    }

    private void CopyCfg(object sender, RoutedEventArgs e)
    {
        if (!RefreshOptions())
            return;
        var enabled = EnableRconBox.IsChecked == true;
        Copy(LaunchOptionsGenerator.BuildCfg(Hotkey, _port, _password, enabled), "mvm_logger.cfg 内容已复制到剪贴板。");
    }

    private void Copy(string text, string success)
    {
        try
        {
            Clipboard.SetText(text);
            SetFeedback(success, FeedbackTone.Success);
        }
        catch (ExternalException)
        {
            SetFeedback("无法写入剪贴板，请重试。", FeedbackTone.Error);
        }
    }

    private void WriteCfg(object sender, RoutedEventArgs e)
    {
        var tfPath = TfPathBox.Text.Trim();
        if (!SteamPathDetector.IsTfPath(tfPath))
        {
            SetFeedback("请选择有效的 TF2 tf 文件夹。", FeedbackTone.Warning);
            TfPathBox.Focus();
            return;
        }

        if (!RefreshOptions())
            return;

        try
        {
            var enabled = EnableRconBox.IsChecked == true;
            LaunchOptionsGenerator.WriteManagedCfg(tfPath, Hotkey, _port, _password, enabled);
            SetFeedback($"已写入 mvm_logger.cfg（热键 {Hotkey}{(enabled ? $"，RCON 端口 {_port}" : "，仅热键模式")}）。", FeedbackTone.Success);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetFeedback(ex.Message, FeedbackTone.Error);
        }
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        var path = TfPathBox.Text.Trim();
        if (path.Length > 0 && !SteamPathDetector.IsTfPath(path))
        {
            SetFeedback("请选择有效的 TF2 tf 文件夹。", FeedbackTone.Warning);
            TfPathBox.Focus();
            return;
        }

        var enteredId = SteamIdBox.Text.Trim();
        var id = SteamIdentity.ParseSteamId64(enteredId);
        if (enteredId.Length > 0 && id is null)
        {
            SetFeedback("请填写有效的本人 SteamID64，或留空自动识别。", FeedbackTone.Warning);
            SteamIdBox.Focus();
            return;
        }

        var enabled = EnableRconBox.IsChecked == true;
        var seconds = SavedConfig.PollSeconds;
        if (enabled && (!int.TryParse(PollSecondsBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out seconds) ||
                        seconds is < 10 or > 120))
        {
            SetFeedback("自动记录间隔须为 10 至 120 秒。", FeedbackTone.Warning);
            PollSecondsBox.Focus();
            return;
        }

        if (!RefreshOptions())
            return;
        try
        {
            if (path.Length > 0)
                LaunchOptionsGenerator.WriteManagedCfg(path, Hotkey, _port, _password, enabled);

            var updated = new AppConfig
            {
                TfPath = path,
                SteamIdOverride = id,
                EnableRcon = enabled,
                PollSeconds = seconds,
                RconPort = _port,
                ProtectedRconPassword = _password.Length > 0 ? ConfigStore.ProtectPassword(_password) : "",
                Hotkey = Hotkey,
                SetupCompleted = true
            };
            _store.Save(updated);
            SavedConfig = updated;
            DialogResult = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            SetFeedback($"无法保存配置。{ex.Message}", FeedbackTone.Error);
        }
    }
}
