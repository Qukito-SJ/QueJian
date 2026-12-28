using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using QueJian.Models;
using QueJian.Services;

namespace QueJian.Views;

public partial class CanvasSettingsDialog : Window
{
    private readonly ProjectBaseline? _firstVideoDefaults;
    private bool _isSyncing;

    public int CanvasWidth { get; private set; } = 1920;
    public int CanvasHeight { get; private set; } = 1080;
    public double CanvasFps { get; private set; } = 60.0;
    public double? CustomDurationSeconds { get; private set; }

    public CanvasSettingsDialog(ProjectBaseline? current, ProjectBaseline? firstVideoDefaults)
    {
        _firstVideoDefaults = firstVideoDefaults;
        _isSyncing = true;
        InitializeComponent();

        int w = current?.Width > 0 ? current.Width : 1920;
        int h = current?.Height > 0 ? current.Height : 1080;
        double fps = current?.Fps > 0 ? current.Fps : 60.0;

        WidthBox.Text = w.ToString();
        HeightBox.Text = h.ToString();
        FpsBox.Text = fps.ToString("0.##", CultureInfo.InvariantCulture);
        SyncFpsCombo(fps);

        bool isAutoDur = !(current?.CustomDurationSeconds is > 0.05);
        AutoDurationCheck.IsChecked = isAutoDur;
        FixedDurationRow.Visibility = isAutoDur ? Visibility.Collapsed : Visibility.Visible;
        DurationBox.Text = (current?.CustomDurationSeconds is > 0.05 ? current.CustomDurationSeconds.Value : 30.0)
            .ToString("0.##", CultureInfo.InvariantCulture);
        ResetFirstVideoBtn.IsEnabled = firstVideoDefaults != null;
        _isSyncing = false;

        Loaded += (_, _) => ThemeManager.ApplyWindowTitleBarTheme(this, ThemeManager.IsDarkMode);
        Closing += (_, _) => Owner?.Activate();
    }

    private void SyncFpsCombo(double fps)
    {
        string match = Math.Abs(fps - 24) < 0.05 ? "24"
            : Math.Abs(fps - 30) < 0.05 ? "30"
            : Math.Abs(fps - 60) < 0.05 ? "60"
            : Math.Abs(fps - 120) < 0.05 ? "120"
            : "custom";

        for (int i = 0; i < FpsCombo.Items.Count; i++)
        {
            if (FpsCombo.Items[i] is ComboBoxItem ci && ci.Tag?.ToString() == match)
            {
                FpsCombo.SelectedIndex = i;
                return;
            }
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag?.ToString() is not string tag || !tag.Contains('x')) return;
        var parts = tag.Split('x');
        WidthBox.Text = parts[0];
        HeightBox.Text = parts[1];
    }

    private void SwapWH_Click(object sender, RoutedEventArgs e)
    {
        var tmp = WidthBox.Text;
        WidthBox.Text = HeightBox.Text;
        HeightBox.Text = tmp;
    }

    private void FpsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncing || FpsBox == null || FpsCombo?.SelectedItem is not ComboBoxItem ci) return;
        var tag = ci.Tag?.ToString();
        if (tag != "custom" && !string.IsNullOrEmpty(tag))
            FpsBox.Text = tag;
    }

    private void AutoDurationCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (FixedDurationRow == null) return;
        FixedDurationRow.Visibility = AutoDurationCheck.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ResetFirstVideo_Click(object sender, RoutedEventArgs e)
    {
        if (_firstVideoDefaults == null) return;
        _isSyncing = true;
        WidthBox.Text = _firstVideoDefaults.Width.ToString();
        HeightBox.Text = _firstVideoDefaults.Height.ToString();
        FpsBox.Text = _firstVideoDefaults.Fps.ToString("0.##", CultureInfo.InvariantCulture);
        SyncFpsCombo(_firstVideoDefaults.Fps);
        AutoDurationCheck.IsChecked = true;
        FixedDurationRow.Visibility = Visibility.Collapsed;
        _isSyncing = false;
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(WidthBox.Text.Trim(), out int w) || w < 64 || w > 7680 ||
            !int.TryParse(HeightBox.Text.Trim(), out int h) || h < 64 || h > 7680)
        {
            ModernDialog.Show(this, "尺寸无效", "请输入有效的画布宽高（64 ~ 7680 像素）。", DialogIconKind.Warning);
            return;
        }
        w = Math.Max(64, (w / 2) * 2);
        h = Math.Max(64, (h / 2) * 2);

        if (!double.TryParse(FpsBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double fps) || fps < 1 || fps > 240)
        {
            ModernDialog.Show(this, "帧率无效", "请输入有效的画布帧率（1 ~ 240 fps）。", DialogIconKind.Warning);
            return;
        }

        double? customDur = null;
        if (AutoDurationCheck.IsChecked != true)
        {
            if (!TryParseDuration(DurationBox.Text.Trim(), out double parsedDur) || parsedDur < 0.5)
            {
                ModernDialog.Show(this, "时长无效", "请输入有效的固定画布时长（如 30、12.5 或 01:30）。", DialogIconKind.Warning);
                return;
            }
            customDur = parsedDur;
        }

        CanvasWidth = w;
        CanvasHeight = h;
        CanvasFps = fps;
        CustomDurationSeconds = customDur;
        DialogResult = true;
    }

    private static bool TryParseDuration(string text, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds))
            return seconds > 0;
        var parts = text.Split(':');
        if (parts.Length == 2 && int.TryParse(parts[0], out int m) && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double s))
        { seconds = m * 60 + s; return seconds > 0; }
        if (parts.Length == 3 && int.TryParse(parts[0], out int hr) && int.TryParse(parts[1], out int m3) && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double s3))
        { seconds = hr * 3600 + m3 * 60 + s3; return seconds > 0; }
        return false;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
