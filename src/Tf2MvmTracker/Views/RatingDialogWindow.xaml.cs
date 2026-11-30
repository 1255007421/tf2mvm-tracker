using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Views;

public partial class RatingDialogWindow : Window
{
    private readonly RadioButton[] _choices;
    internal PlayerTier SelectedTier { get; private set; }
    internal bool ClearRequested { get; private set; }
    internal bool UploadRequested => UploadBox.IsChecked == true;
    internal string Reason => ReasonBox.Text.Trim();

    internal RatingDialogWindow(TeammateRecord player, bool canUpload)
    {
        InitializeComponent();
        WindowTheme.Apply(this);
        var workArea = SystemParameters.WorkArea;
        if (workArea.Height > 0)
            MaxHeight = Math.Max(MinHeight, workArea.Height - 24);
        NicknameText.Text = player.Nickname;
        NicknameText.ToolTip = player.Nickname;
        SteamIdText.Text = player.SteamId64.ToString(CultureInfo.InvariantCulture);
        var local = player.Rating?.Local;
        _choices = [RedRadio, OrangeRadio, YellowRadio, GreenRadio];
        foreach (var option in _choices)
            option.IsChecked = local is not null && Equals(option.Tag, local.Tier);
        ClearButton.Visibility = local is null ? Visibility.Collapsed : Visibility.Visible;
        ReasonBox.Text = local?.Reason ?? "";
        UploadBox.IsEnabled = canUpload;
        if (!canUpload)
            UploadBox.ToolTip = "请先在预警与云端设置中填写云端服务地址。";
        if (player.Rating?.Cloud is { } cloud)
            CloudCard.DataContext = new CloudReference(cloud.Tier, PlayerTierHelper.ShortLabel(cloud.Tier), PlayerTierHelper.CloudDetails(cloud));
        else
            CloudCard.Visibility = Visibility.Collapsed;
    }

    private sealed record CloudReference(PlayerTier Tier, string Label, string Details);

    private void AppendPhrase(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Content: string phrase })
        {
            ReasonBox.AppendText(ReasonBox.Text.Length == 0 ? phrase : $"；{phrase}");
            ReasonBox.CaretIndex = ReasonBox.Text.Length;
            ReasonBox.Focus();
        }
    }

    private void SaveRating(object sender, RoutedEventArgs e)
    {
        if (_choices.FirstOrDefault(option => option.IsChecked == true)?.Tag is not PlayerTier tier)
        {
            FeedbackText.Text = "请选择一个本地分级。";
            FeedbackText.Visibility = Visibility.Visible;
            return;
        }
        SelectedTier = tier;
        DialogResult = true;
    }

    private void ClearRating(object sender, RoutedEventArgs e)
    {
        ClearRequested = true;
        DialogResult = true;
    }
}
