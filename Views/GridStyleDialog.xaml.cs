using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace QueJian.Views;

public partial class GridStyleDialog : Window
{
    private bool _isSyncing;

    public bool IsDashed { get; private set; } = true;
    public string ColorHex { get; private set; } = "#00B4D8";
    public double GridOpacity { get; private set; } = 0.85;
    public double GridThickness { get; private set; } = 1.5;

    public Action<bool, string, double, double>? OnLiveStyleChanged { get; set; }

    public GridStyleDialog(bool isDashed, string colorHex, double opacity, double thickness)
    {
        _isSyncing = true;
        InitializeComponent();

        IsDashed = isDashed;
        ColorHex = NormalizeHex(colorHex);
        GridOpacity = Math.Clamp(opacity, 0.1, 1.0);
        GridThickness = Math.Clamp(thickness, 1.0, 3.0);

        SyncControlsFromState();
        _isSyncing = false;
    }

    private void SyncControlsFromState()
    {
        DashedBtn.IsChecked = IsDashed;
        SolidBtn.IsChecked = !IsDashed;
        ColorHexBox.Text = ColorHex;
        UpdatePreviewSwatch(ColorHex);
        OpacitySlider.Value = Math.Round(GridOpacity * 100.0);
        OpacityText.Text = $"{(int)Math.Round(GridOpacity * 100.0)}%";
        ThicknessSlider.Value = GridThickness;
        ThicknessText.Text = $"{GridThickness:0.0}px";
    }

    private void EmitLive()
    {
        if (_isSyncing) return;
        OnLiveStyleChanged?.Invoke(IsDashed, ColorHex, GridOpacity, GridThickness);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void LineStyleBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;
        IsDashed = ReferenceEquals(sender, DashedBtn);
        _isSyncing = true;
        DashedBtn.IsChecked = IsDashed;
        SolidBtn.IsChecked = !IsDashed;
        _isSyncing = false;
        EmitLive();
    }

    private void Swatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string hex) return;
        ColorHex = NormalizeHex(hex);
        _isSyncing = true;
        ColorHexBox.Text = ColorHex;
        UpdatePreviewSwatch(ColorHex);
        _isSyncing = false;
        EmitLive();
    }

    private void ColorHexBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isSyncing || ColorHexBox == null || ColorPreviewSwatch == null) return;
        var text = ColorHexBox.Text?.Trim() ?? "";
        if (!text.StartsWith('#')) text = "#" + text;
        if (TryParseColor(text, out var color))
        {
            ColorHex = text.ToUpperInvariant();
            ColorPreviewSwatch.Background = new SolidColorBrush(color);
            EmitLive();
        }
    }

    private void StyleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSyncing || OpacitySlider == null || ThicknessSlider == null || OpacityText == null || ThicknessText == null)
            return;
        GridOpacity = Math.Clamp(OpacitySlider.Value / 100.0, 0.1, 1.0);
        GridThickness = Math.Clamp(ThicknessSlider.Value, 1.0, 3.0);
        OpacityText.Text = $"{(int)Math.Round(GridOpacity * 100.0)}%";
        ThicknessText.Text = $"{GridThickness:0.0}px";
        EmitLive();
    }

    private void ResetDefault_Click(object sender, RoutedEventArgs e)
    {
        _isSyncing = true;
        IsDashed = true;
        ColorHex = "#00B4D8";
        GridOpacity = 0.85;
        GridThickness = 1.5;
        SyncControlsFromState();
        _isSyncing = false;
        EmitLive();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void UpdatePreviewSwatch(string hex)
    {
        if (TryParseColor(hex, out var c))
            ColorPreviewSwatch.Background = new SolidColorBrush(c);
    }

    private static string NormalizeHex(string? hex)
    {
        var t = (hex ?? "").Trim();
        if (!t.StartsWith('#')) t = "#" + t;
        return TryParseColor(t, out _) ? t.ToUpperInvariant() : "#00B4D8";
    }

    public static bool TryParseColor(string hex, out Color color)
    {
        color = Color.FromRgb(0x00, 0xB4, 0xD8);
        try
        {
            if (hex.Length is 7 or 9 && ColorConverter.ConvertFromString(hex) is Color c)
            {
                color = c;
                return true;
            }
        }
        catch { }
        return false;
    }
}
