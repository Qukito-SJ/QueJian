using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using QueJian.Services;

namespace QueJian.Views;

public partial class SettingsDialog : Window
{
    private readonly AppSettings _settings;
    private readonly HotkeyService _hotkeys;
    private readonly Func<Task>? _manualBackupAsync;
    private readonly Func<Task>? _restoreBackupAsync;
    private readonly Dictionary<HotkeyAction, Button> _bindingButtons = new();
    private HotkeyAction? _recordingAction;
    private bool _isUpdatingUi;

    public SettingsDialog(
        AppSettings settings,
        HotkeyService hotkeys,
        Func<Task>? manualBackupAsync = null,
        Func<Task>? restoreBackupAsync = null,
        bool openGeneralTab = false)
    {
        _settings = settings;
        _hotkeys = hotkeys;
        _manualBackupAsync = manualBackupAsync;
        _restoreBackupAsync = restoreBackupAsync;

        _isUpdatingUi = true;
        InitializeComponent();
        LoadGeneralSettings();
        BuildHotkeyRows();
        _isUpdatingUi = false;

        if (openGeneralTab)
            SwitchTab(showHotkeys: false);

        Loaded += (_, _) =>
        {
            ThemeManager.ApplyWindowTitleBarTheme(this, ThemeManager.IsDarkMode);
            RefreshBackupStatus();
        };
        Closing += (_, _) => Owner?.Activate();
    }

    private void LoadGeneralSettings()
    {
        AutoSaveEnableCheck.IsChecked = _settings.AutoSaveEnabled;
        AutoSaveIntervalBox.Text = Math.Clamp(_settings.AutoSaveIntervalMinutes, 1, 120).ToString();
        AutoSaveIntervalRow.IsEnabled = _settings.AutoSaveEnabled;

        DarkThemeBtn.IsChecked = ThemeManager.IsDarkMode;
        LightThemeBtn.IsChecked = !ThemeManager.IsDarkMode;

        DefaultExportFolderBox.Text = _settings.DefaultExportFolder;
        BackupPathText.Text = $"备份目录：{AppSettingsService.GetAutoBackupDir()}";
    }

    private void RefreshBackupStatus()
    {
        var latest = AppSettingsService.GetLatestAutoBackupPath();
        if (latest != null)
        {
            var info = new FileInfo(latest);
            LastBackupTimeText.Text = $"最近备份：{info.LastWriteTime:yyyy-MM-dd HH:mm:ss}（{Models.MediaAsset.FormatBytes(info.Length)}）";
        }
        else
        {
            LastBackupTimeText.Text = "最近备份：暂无（导入素材后将按设定间隔自动备份）";
        }
    }

    private void BuildHotkeyRows()
    {
        HotkeysListPanel.Children.Clear();
        _bindingButtons.Clear();

        string lastCategory = string.Empty;
        foreach (var info in HotkeyService.AllActions)
        {
            if (info.Category != lastCategory)
            {
                lastCategory = info.Category;
                var catHeader = new TextBlock
                {
                    Text = info.Category,
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(4, lastCategory == HotkeyService.AllActions[0].Category ? 2 : 12, 0, 5)
                };
                catHeader.SetResourceReference(TextBlock.ForegroundProperty, "AccentSoftTextBrush");
                HotkeysListPanel.Children.Add(catHeader);
            }

            var rowBorder = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 7, 10, 7),
                Margin = new Thickness(0, 0, 0, 4)
            };
            rowBorder.SetResourceReference(Border.BackgroundProperty, "BgCardBrush");
            rowBorder.SetResourceReference(Border.BorderBrushProperty, "BorderBrushTheme");

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameText = new TextBlock
            {
                Text = info.DisplayName,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
            nameText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            grid.Children.Add(nameText);

            var defHint = new TextBlock
            {
                Text = $"默认: {HotkeyService.ToDisplaySymbol(info.DefaultGesture)}",
                FontSize = 10.5,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0)
            };
            defHint.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            Grid.SetColumn(defHint, 1);
            grid.Children.Add(defHint);

            var btn = new Button
            {
                Content = HotkeyService.ToDisplaySymbol(_hotkeys.GetBindingText(info.Action)),
                MinWidth = 110,
                Height = 28,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11.5,
                Style = (Style)FindResource("StudioButton"),
                Tag = info.Action
            };
            btn.Click += BindingButton_Click;
            Grid.SetColumn(btn, 2);
            grid.Children.Add(btn);

            _bindingButtons[info.Action] = btn;
            rowBorder.Child = grid;
            HotkeysListPanel.Children.Add(rowBorder);
        }
    }

    private void RefreshAllBindingButtons()
    {
        foreach (var kv in _bindingButtons)
        {
            if (_recordingAction == kv.Key)
            {
                kv.Value.Content = "请按键...";
                kv.Value.SetResourceReference(Button.StyleProperty, "PrimaryButton");
            }
            else
            {
                kv.Value.Content = HotkeyService.ToDisplaySymbol(_hotkeys.GetBindingText(kv.Key));
                kv.Value.SetResourceReference(Button.StyleProperty, "StudioButton");
            }
        }
    }

    private void BindingButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not HotkeyAction action) return;
        _recordingAction = action;
        var info = HotkeyService.AllActions.First(a => a.Action == action);
        HotkeyHintText.Text = $"正在为「{info.DisplayName}」录制快捷键 —— 请直接按下新按键或组合键（Esc 取消）。";
        RefreshAllBindingButtons();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_recordingAction.HasValue) return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            _recordingAction = null;
            HotkeyHintText.Text = "已取消录制。点击任意快捷键按钮即可重新绑定。";
            RefreshAllBindingButtons();
            e.Handled = true;
            return;
        }

        if (HotkeyService.IsModifierOnlyKey(key))
        {
            e.Handled = true;
            return;
        }

        var mods = Keyboard.Modifiers;
        var gesture = HotkeyService.FormatGesture(mods, key);
        if (string.IsNullOrWhiteSpace(gesture)) return;

        var targetAction = _recordingAction.Value;
        var displaced = _hotkeys.SetBinding(targetAction, gesture);
        _recordingAction = null;

        var targetInfo = HotkeyService.AllActions.First(a => a.Action == targetAction);
        if (displaced.HasValue)
        {
            var oldInfo = HotkeyService.AllActions.First(a => a.Action == displaced.Value);
            HotkeyHintText.Text = $"✓ 已将「{targetInfo.DisplayName}」设为 {HotkeyService.ToDisplaySymbol(gesture)}（原占用项「{oldInfo.DisplayName}」已自动解绑）。";
        }
        else
        {
            HotkeyHintText.Text = $"✓ 已将「{targetInfo.DisplayName}」设为 {HotkeyService.ToDisplaySymbol(gesture)}。";
        }

        RefreshAllBindingButtons();
        e.Handled = true;
    }

    private void ResetHotkeys_Click(object sender, RoutedEventArgs e)
    {
        _recordingAction = null;
        _hotkeys.ResetToDefaults();
        RefreshAllBindingButtons();
        HotkeyHintText.Text = "已恢复全部默认快捷键。";
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        SwitchTab(ReferenceEquals(sender, HotkeysTabBtn));
    }

    private void SwitchTab(bool showHotkeys)
    {
        _recordingAction = null;
        HotkeysTabBtn.IsChecked = showHotkeys;
        GeneralTabBtn.IsChecked = !showHotkeys;
        HotkeysPanel.Visibility = showHotkeys ? Visibility.Visible : Visibility.Collapsed;
        GeneralPanel.Visibility = showHotkeys ? Visibility.Collapsed : Visibility.Visible;
        ResetHotkeysBtn.Visibility = showHotkeys ? Visibility.Visible : Visibility.Collapsed;
        RefreshAllBindingButtons();
    }

    private void AutoSaveCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi) return;
        bool enabled = AutoSaveEnableCheck.IsChecked == true;
        _settings.AutoSaveEnabled = enabled;
        AutoSaveIntervalRow.IsEnabled = enabled;
    }

    private void AutoSaveIntervalBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingUi) return;
        if (int.TryParse(AutoSaveIntervalBox.Text, out var mins))
            _settings.AutoSaveIntervalMinutes = Math.Clamp(mins, 1, 120);
    }

    private void QuickInterval_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || !int.TryParse(b.Tag?.ToString(), out var mins)) return;
        AutoSaveIntervalBox.Text = mins.ToString();
        _settings.AutoSaveIntervalMinutes = mins;
    }

    private void ThemeChoice_Click(object sender, RoutedEventArgs e)
    {
        bool dark = ReferenceEquals(sender, DarkThemeBtn);
        DarkThemeBtn.IsChecked = dark;
        LightThemeBtn.IsChecked = !dark;
        _settings.IsDarkMode = dark;
        ThemeManager.ApplyTheme(dark);
    }

    private void BrowseDefaultExport_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择默认导出目录",
            InitialDirectory = Directory.Exists(DefaultExportFolderBox.Text)
                ? DefaultExportFolderBox.Text
                : Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
        };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            DefaultExportFolderBox.Text = dlg.FolderName;
            _settings.DefaultExportFolder = dlg.FolderName;
        }
    }

    private async void ManualBackup_Click(object sender, RoutedEventArgs e)
    {
        if (_manualBackupAsync == null) return;
        await _manualBackupAsync();
        RefreshBackupStatus();
    }

    private async void RestoreBackup_Click(object sender, RoutedEventArgs e)
    {
        if (_restoreBackupAsync == null) return;
        if (AppSettingsService.GetLatestAutoBackupPath() == null)
        {
            ModernDialog.Show(this, "恢复备份", "当前没有可恢复的自动备份文件。", DialogIconKind.Info);
            return;
        }
        await _restoreBackupAsync();
        Close();
    }

    private void OpenBackupDir_Click(object sender, RoutedEventArgs e)
    {
        var dir = AppSettingsService.GetAutoBackupDir();
        Process.Start("explorer.exe", dir);
    }

    private void SaveAndClose_Click(object sender, RoutedEventArgs e)
    {
        _settings.AutoSaveEnabled = AutoSaveEnableCheck.IsChecked == true;
        if (int.TryParse(AutoSaveIntervalBox.Text, out var mins))
            _settings.AutoSaveIntervalMinutes = Math.Clamp(mins, 1, 120);
        if (!string.IsNullOrWhiteSpace(DefaultExportFolderBox.Text))
            _settings.DefaultExportFolder = DefaultExportFolderBox.Text.Trim();
        _settings.IsDarkMode = ThemeManager.IsDarkMode;
        _settings.Hotkeys = _hotkeys.ToDictionary();
        AppSettingsService.Save(_settings);

        DialogResult = true;
        Close();
    }
}
