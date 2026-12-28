using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace QueJian.Views;

public enum DialogIconKind
{
    Info,
    Success,
    Warning,
    Error,
    Question
}

public enum DialogChoice
{
    Primary,
    Secondary,
    Cancel
}

public partial class ModernDialog : Window
{
    private DialogChoice _choice = DialogChoice.Cancel;

    private ModernDialog(
        string title,
        string message,
        DialogIconKind icon,
        bool showCancel,
        string confirmText,
        string cancelText,
        string? secondaryText = null)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        ConfirmBtn.Content = confirmText;
        CancelBtn.Content = cancelText;
        CancelBtn.Visibility = showCancel ? Visibility.Visible : Visibility.Collapsed;
        if (!string.IsNullOrEmpty(secondaryText))
        {
            SecondaryBtn.Content = secondaryText;
            SecondaryBtn.Visibility = Visibility.Visible;
        }

        var (glyph, colorHex) = icon switch
        {
            DialogIconKind.Success => ("✓", "#16A34A"),
            DialogIconKind.Warning => ("!", "#D97706"),
            DialogIconKind.Error => ("✕", "#DC2626"),
            DialogIconKind.Question => ("?", "#2563EB"),
            _ => ("i", "#2563EB")
        };

        IconGlyph.Text = glyph;
        IconBadge.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colorHex));
        Closing += (_, _) => Owner?.Activate();
    }

    public static void Show(
        Window? owner,
        string title,
        string message,
        DialogIconKind icon = DialogIconKind.Info,
        string okText = "确定")
    {
        var resolvedOwner = owner ?? Application.Current?.MainWindow;
        var dlg = new ModernDialog(title, message, icon, showCancel: false, okText, "取消");
        if (resolvedOwner != null && resolvedOwner.IsVisible) dlg.Owner = resolvedOwner;
        else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dlg.ShowDialog();
        resolvedOwner?.Activate();
    }

    public static bool Confirm(
        Window? owner,
        string title,
        string message,
        string confirmText = "确定",
        string cancelText = "取消",
        DialogIconKind icon = DialogIconKind.Question)
    {
        var resolvedOwner = owner ?? Application.Current?.MainWindow;
        var dlg = new ModernDialog(title, message, icon, showCancel: true, confirmText, cancelText);
        if (resolvedOwner != null && resolvedOwner.IsVisible) dlg.Owner = resolvedOwner;
        else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var result = dlg.ShowDialog() == true;
        resolvedOwner?.Activate();
        return result;
    }

    public static DialogChoice ShowThreeWay(
        Window? owner,
        string title,
        string message,
        string primaryText,
        string secondaryText,
        string cancelText = "取消",
        DialogIconKind icon = DialogIconKind.Question)
    {
        var resolvedOwner = owner ?? Application.Current?.MainWindow;
        var dlg = new ModernDialog(title, message, icon, showCancel: true, primaryText, cancelText, secondaryText);
        if (resolvedOwner != null && resolvedOwner.IsVisible) dlg.Owner = resolvedOwner;
        else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dlg.ShowDialog();
        resolvedOwner?.Activate();
        return dlg._choice;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        _choice = DialogChoice.Primary;
        DialogResult = true;
    }

    private void Secondary_Click(object sender, RoutedEventArgs e)
    {
        _choice = DialogChoice.Secondary;
        DialogResult = false;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _choice = DialogChoice.Cancel;
        DialogResult = false;
    }
}
