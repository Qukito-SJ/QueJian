using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using QueJian.Controls;
using QueJian.Models;
using QueJian.Services;
using QueJian.Views;

namespace QueJian;

public partial class MainWindow : Window
{
    private const string BaseTitle = "雀剪 v1.7.0 — 自由形变旋转与画布截帧工作站";

    private readonly ObservableCollection<MediaAsset> _mediaBin = new();
    private readonly Dictionary<string, MediaAsset> _assetsById = new();
    private readonly List<TimelineTrack> _tracks = new();
    private readonly List<TimelineMarker> _markers = new();
    private readonly List<ActivePreviewLayer> _layerBuffer = new(8); // Reused zero-alloc buffer
    private readonly List<ActiveAudioLayer> _audioLayerBuffer = new(8);
    private double _vuSmoothedLevel;
    private double _vuPreviewPulseUntil;
    private double _vuPreviewDb;
    private Point _binDragStartPt;
    private MediaAsset? _binDragAsset;
    private readonly UndoRedoManager _undo = new();
    private readonly ExportService _exportService = new();
    private readonly HotkeyService _hotkeys = new();
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _autoSaveTimer = new();

    private ProjectBaseline? _baseline;
    private ProjectBaseline? _firstVideoBaseline;
    private TimelineClip? _selectedClip;
    private double _playheadSeconds;
    private bool _isPlaying;
    private double _playbackSpeed = 1.0;
    private bool _playbackBackward;
    private bool _isProjectDirty;
    private string _currentProjectPath = string.Empty;
    private bool _isUpdatingUi;
    private bool _isUpdatingInspector;
    private bool _isSyncingScrollbars;
    private bool _pendingInspectorUndo;
    private bool _suppressThemePersist;

    // 120–180+ FPS playback & scrub optimization state
    private double _lastTelemetryUpdate;
    private double _lastRenderTime;
    private double _lastMpvPollTime;
    private double _lastScrubSeekTime;
    private readonly Stopwatch _appClock = Stopwatch.StartNew();

    private static readonly string[] VideoPalette = { "#2563EB", "#1D4ED8", "#3B82F6", "#4F46E5" };
    private static readonly string[] ImagePalette = { "#7C3AED", "#6D28D9", "#8B5CF6" };
    private static readonly string[] AudioPalette = { "#0F766E", "#0D9488", "#059669", "#0891B2" };
    private static readonly string[] SubPalette = { "#B45309", "#D97706", "#CA8A04" };

    public MainWindow()
    {
        _settings = AppSettingsService.Load();
        _hotkeys.LoadFromDictionary(_settings.Hotkeys);

        _isUpdatingUi = true;
        InitializeComponent();
        _isUpdatingUi = false;

        MediaBinList.ItemsSource = _mediaBin;
        ApplyMediaBinViewMode(_settings.MediaBinThumbnailView, persist: false);
        ApplyPreviewQualityDivisor(_settings.PreviewQualityDivisor, persist: false);
        TimelineCtrl.BindData(_tracks, _assetsById, _markers);

        ThemeManager.ThemeChanged += OnThemeChanged;
        _autoSaveTimer.Tick += async (_, _) => await RunAutoBackupAsync(silent: true);

        TimelineCtrl.PlayheadScrubbed += OnPlayheadScrubbedThrottled;
        TimelineCtrl.ScrubEnded += OnScrubEnded;
        TimelineCtrl.ScrollMetricsChanged += SyncScrollBarsFromTimeline;
        TimelineCtrl.UndoCheckpointRequested += snap =>
        {
            _undo.PushUndo(snap);
            UpdateUndoRedoButtons();
            MarkDirty();
        };
        TimelineCtrl.TimelineModified += () =>
        {
            MarkDirty();
            UpdateTotalDurationText();
            RefreshInspector(_selectedClip);
            SyncScrollBarsFromTimeline();
            SyncPreviewLayers(forceSeek: false);
        };
        TimelineCtrl.ActiveClipSelectionChanged += clip =>
        {
            _selectedClip = clip;
            RefreshInspector(clip);
            MediaAsset? asset = null;
            if (clip != null) _assetsById.TryGetValue(clip.AssetId, out asset);
            MultiPreview.SetSelectedClip(clip, asset);
        };
        TimelineCtrl.ZoomChanged += pps =>
        {
            double sliderVal = PpsToSliderValue(pps);
            if (Math.Abs(ZoomSlider.Value - sliderVal) > 0.4)
            {
                _isUpdatingUi = true;
                ZoomSlider.Value = sliderVal;
                _isUpdatingUi = false;
            }
            SyncScrollBarsFromTimeline();
        };
        TimelineCtrl.FpsUpdated += fps => UiFpsText.Text = $"UI: {fps:0} FPS";
        TimelineCtrl.TrackExtractRequested += async tr => await ExtractTrackAsync(tr);
        TimelineCtrl.TrackRenameRequested += RenameTrack;
        TimelineCtrl.TrackDeleteRequested += DeleteTrack;
        TimelineCtrl.AddVideoTrackRequested += () => AddVideoTrack_Click(this, new RoutedEventArgs());
        TimelineCtrl.AddAudioTrackRequested += () => AddAudioTrack_Click(this, new RoutedEventArgs());
        TimelineCtrl.TrackStateChanged += _ =>
        {
            MarkDirty();
            SyncPreviewLayers(forceSeek: false);
        };
        TimelineCtrl.FilesDropped += async files => await ImportFilesAsync(files, addToTimeline: true);
        TimelineCtrl.MediaAssetDroppedOnTimeline += (asset, dropTime, targetTrackIdx) =>
        {
            var added = AddAssetToTimelineAt(asset, dropTime, targetTrackIdx, recordUndo: true);
            if (added != null)
            {
                TimelineCtrl.ClearSelection();
                added.IsSelected = true;
                _selectedClip = added;
                RefreshInspector(added);
                MultiPreview.SetSelectedClip(added, asset);
            }
            UpdateTotalDurationText();
            SyncScrollBarsFromTimeline();
            SyncPreviewLayers(forceSeek: true);
            SetStatus($"已拖入「{asset.FileName}」到 {MediaAsset.FormatTime(dropTime)}");
        };
        TimelineCtrl.MarkerAddRequested += t => AddMarkerAt(t);
        TimelineCtrl.MarkerRenameRequested += RenameMarker;
        TimelineCtrl.MarkerDeleteRequested += DeleteMarker;
        TimelineCtrl.FreezeFrameRequested += async () => await FreezeCurrentFrameAsync();
        TimelineCtrl.ToggleReverseRequested += ToggleReverseSelectedClips;

        // Multi-Layer Preview interactive move + 4-corner scale handles + wheel zoom
        MultiPreview.TransformEditStarted += () =>
        {
            _undo.PushUndo(TimelineSnapshot.Capture(_tracks, _playheadSeconds, "画布拖拽调整", _markers));
            UpdateUndoRedoButtons();
            MarkDirty();
        };
        MultiPreview.ClipTransformChanged += clip =>
        {
            MarkDirty();
            RefreshInspector(clip);
            SyncPreviewLayers(forceSeek: false);
        };
        MultiPreview.PreviewWheelZoomRequested += OnPreviewWheelZoom;
        MultiPreview.PreviewContextActionRequested += OnPreviewContextAction;

        CompositionTarget.Rendering += OnRenderTick;
        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        bool previousShutdownUnclean = !_settings.LastShutdownClean;
        _settings.LastShutdownClean = false;
        AppSettingsService.Save(_settings);

        _suppressThemePersist = true;
        ThemeManager.ApplyTheme(_settings.IsDarkMode);
        ThemeManager.ApplyWindowTitleBarTheme(this, _settings.IsDarkMode);
        _suppressThemePersist = false;
        ThemeToggleBtn.Content = _settings.IsDarkMode ? "☀ 亮色" : "🌙 暗色";
        TimelineCtrl.ApplyTheme(_settings.IsDarkMode);
        MultiPreview.ApplyGridStyle(_settings.GridDashed, _settings.GridColorHex, _settings.GridOpacity, _settings.GridThickness);
        UpdateCacheButtonText();
        RefreshShortcutHints();
        ConfigureAutoSaveTimer();
        UpdateTitle();
        UpdateMediaBinEmptyHint();

        var args = Environment.GetCommandLineArgs();
        var openFiles = new List<string>();
        bool startLight = false;
        bool startDark = false;

        for (int i = 1; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--open", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                openFiles.Add(args[++i]);
            else if (string.Equals(args[i], "--light", StringComparison.OrdinalIgnoreCase))
                startLight = true;
            else if (string.Equals(args[i], "--dark", StringComparison.OrdinalIgnoreCase))
                startDark = true;
            else if (File.Exists(args[i]))
                openFiles.Add(args[i]);
        }

        if (startLight)
        {
            _suppressThemePersist = true;
            ThemeManager.ApplyTheme(false);
            _suppressThemePersist = false;
        }
        else if (startDark)
        {
            _suppressThemePersist = true;
            ThemeManager.ApplyTheme(true);
            _suppressThemePersist = false;
        }

        if (openFiles.Count > 0)
        {
            await ImportFilesAsync(openFiles.ToArray(), addToTimeline: true);
        }
        else if (previousShutdownUnclean && AppSettingsService.GetLatestAutoBackupPath() != null)
        {
            if (ModernDialog.Confirm(this, "发现未正常保存的自动备份",
                    "检测到上次程序未正常退出，是否一键恢复最近一次的自动备份工程？",
                    confirmText: "恢复备份", cancelText: "忽略", icon: DialogIconKind.Question))
            {
                await RestoreLatestAutoBackupAsync();
            }
        }

        SyncScrollBarsFromTimeline();
        SyncPreviewLayers(forceSeek: true, exactSeek: true);
    }

    private void MarkDirty()
    {
        if (!_isProjectDirty)
        {
            _isProjectDirty = true;
            UpdateTitle();
        }
    }

    private void ClearDirty()
    {
        _isProjectDirty = false;
        UpdateTitle();
    }

    private void UpdateTitle()
    {
        var projName = string.IsNullOrWhiteSpace(_currentProjectPath) ? "" : $" [{Path.GetFileNameWithoutExtension(_currentProjectPath)}]";
        var star = _isProjectDirty ? "* " : "";
        Title = $"{star}{BaseTitle}{projName}";
    }

    #region Timeline ScrollBars & Track Management
    private void SyncScrollBarsFromTimeline()
    {
        if (_isSyncingScrollbars || TimelineVScroll == null || TimelineHScroll == null) return;
        _isSyncingScrollbars = true;

        double maxY = TimelineCtrl.GetMaxScrollY();
        TimelineVScroll.Maximum = maxY;
        TimelineVScroll.ViewportSize = Math.Max(40, TimelineCtrl.GetViewportHeight());
        TimelineVScroll.Value = Math.Clamp(TimelineCtrl.ScrollY, 0, maxY);
        TimelineVScroll.IsEnabled = maxY > 0.5;

        double maxX = TimelineCtrl.GetMaxScrollX();
        TimelineHScroll.Maximum = maxX;
        TimelineHScroll.ViewportSize = Math.Max(40, TimelineCtrl.GetViewportWidth());
        TimelineHScroll.Value = Math.Clamp(TimelineCtrl.ScrollX, 0, maxX);
        TimelineHScroll.IsEnabled = maxX > 0.5;

        _isSyncingScrollbars = false;
    }

    private void TimelineVScroll_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSyncingScrollbars) return;
        _isSyncingScrollbars = true;
        TimelineCtrl.ScrollY = TimelineVScroll.Value;
        _isSyncingScrollbars = false;
    }

    private void TimelineHScroll_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSyncingScrollbars) return;
        _isSyncingScrollbars = true;
        TimelineCtrl.ScrollX = TimelineHScroll.Value;
        _isSyncingScrollbars = false;
    }

    private void TrackHeightUp_Click(object sender, RoutedEventArgs e) => TimelineCtrl.AdjustAllTrackHeights(10);
    private void TrackHeightDown_Click(object sender, RoutedEventArgs e) => TimelineCtrl.AdjustAllTrackHeights(-10);
    private void TrackHeightReset_Click(object sender, RoutedEventArgs e) => TimelineCtrl.ResetAllTrackHeights();

    private void DeleteTrack(TimelineTrack track)
    {
        if (track.Clips.Count > 0)
        {
            if (!ModernDialog.Confirm(this, "删除轨道确认",
                    $"轨道「{track.Name}」中还包含 {track.Clips.Count} 个片段。\n\n删除轨道后将一并移除这些片段（支持 Ctrl+Z 撤销），是否继续？",
                    confirmText: "删除轨道", cancelText: "取消", icon: DialogIconKind.Warning))
                return;
        }

        _undo.PushUndo(TimelineSnapshot.Capture(_tracks, _playheadSeconds, $"删除轨道 {track.Name}"));
        UpdateUndoRedoButtons();

        _tracks.Remove(track);
        if (_selectedClip != null && _selectedClip.TrackId == track.Id)
        {
            _selectedClip = null;
            RefreshInspector(null);
            MultiPreview.SetSelectedClip(null, null);
        }

        MarkDirty();
        TimelineCtrl.InvalidateWaveformCache();
        TimelineCtrl.RequestRedraw();
        SyncScrollBarsFromTimeline();
        UpdateTotalDurationText();
        SyncPreviewLayers(forceSeek: false);
        SetStatus($"已删除轨道「{track.Name}」（可按 Ctrl+Z 撤销）");
    }
    #endregion

    #region Media Bin View Mode (List / Thumbnail Grid) & Double-Click Import
    private void MediaBinViewMode_Click(object sender, RoutedEventArgs e)
    {
        bool isGrid = ReferenceEquals(sender, BinGridViewBtn);
        ApplyMediaBinViewMode(isGrid, persist: true);
    }

    private void ApplyMediaBinViewMode(bool isGrid, bool persist)
    {
        BinListViewBtn.IsChecked = !isGrid;
        BinGridViewBtn.IsChecked = isGrid;
        MediaBinList.ItemTemplate = (DataTemplate)FindResource(isGrid ? "MediaBinGridTemplate" : "MediaBinListTemplate");
        MediaBinList.ItemsPanel = (ItemsPanelTemplate)FindResource(isGrid ? "MediaBinWrapPanel" : "MediaBinStackPanel");
        if (persist)
        {
            _settings.MediaBinThumbnailView = isGrid;
            AppSettingsService.Save(_settings);
        }
    }

    private void UpdateMediaBinEmptyHint()
    {
        if (MediaBinEmptyHint != null)
            MediaBinEmptyHint.Visibility = _mediaBin.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MediaBinList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _binDragStartPt = e.GetPosition(MediaBinList);
        _binDragAsset = null;
        DependencyObject? src = e.OriginalSource as DependencyObject;
        while (src != null && src != MediaBinList)
        {
            if (src is ListBoxItem lbi && lbi.DataContext is MediaAsset a)
            {
                _binDragAsset = a;
                break;
            }
            src = VisualTreeHelper.GetParent(src);
        }
    }

    private void MediaBinList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _binDragAsset == null) return;
        var pt = e.GetPosition(MediaBinList);
        if (Math.Abs(pt.X - _binDragStartPt.X) >= SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(pt.Y - _binDragStartPt.Y) >= SystemParameters.MinimumVerticalDragDistance)
        {
            var asset = _binDragAsset;
            _binDragAsset = null;
            var data = new DataObject(HighFpsTimelineControl.MediaAssetDragFormat, asset.Id);
            DragDrop.DoDragDrop(MediaBinList, data, DragDropEffects.Copy);
        }
    }

    private void MediaBinList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Walk up visual tree to check whether user double-clicked on an item or empty area
        DependencyObject? src = e.OriginalSource as DependencyObject;
        ListBoxItem? clickedItem = null;
        while (src != null && src != MediaBinList)
        {
            if (src is ListBoxItem lbi) { clickedItem = lbi; break; }
            src = VisualTreeHelper.GetParent(src);
        }

        if (clickedItem == null)
        {
            // Double-clicked empty space -> Import Media!
            ImportMedia_Click(sender, e);
            return;
        }

        if (clickedItem.DataContext is MediaAsset asset)
        {
            AddAssetToTimeline(asset, recordUndo: true);
            UpdateTotalDurationText();
            SyncScrollBarsFromTimeline();
            SyncPreviewLayers(forceSeek: true);
        }
    }
    #endregion

    #region Preview Canvas Zoom & Wheel
    private void PreviewQualityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi || PreviewQualityCombo?.SelectedItem is not ComboBoxItem item) return;
        if (int.TryParse(item.Tag?.ToString(), out var div))
            ApplyPreviewQualityDivisor(div, persist: true);
    }

    private void ApplyPreviewQualityDivisor(int divisor, bool persist)
    {
        int valid = divisor is 1 or 2 or 4 ? divisor : 1;
        MultiPreview.PreviewQualityDivisor = valid;
        if (PreviewQualityCombo != null)
        {
            _isUpdatingUi = true;
            for (int i = 0; i < PreviewQualityCombo.Items.Count; i++)
            {
                if (PreviewQualityCombo.Items[i] is ComboBoxItem ci && ci.Tag?.ToString() == valid.ToString())
                {
                    PreviewQualityCombo.SelectedIndex = i;
                    break;
                }
            }
            _isUpdatingUi = false;
        }
        if (persist)
        {
            _settings.PreviewQualityDivisor = valid;
            AppSettingsService.Save(_settings);
            var label = valid switch { 2 => "1/2 画质", 4 => "1/4 极速画质", _ => "原画" };
            SetStatus($"实时预览画质已切为：{label}（导出始终保持原画质）");
        }
        SyncPreviewLayers(forceSeek: false);
    }

    private void PreviewZoomCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi || PreviewZoomCombo?.SelectedItem is not ComboBoxItem item) return;
        var tag = item.Tag?.ToString() ?? "fit";
        if (tag == "fit") MultiPreview.PreviewZoomPercent = 0;
        else if (double.TryParse(tag, out var pct)) MultiPreview.PreviewZoomPercent = pct;
    }

    private void SetPreviewZoomPercent(double pct)
    {
        MultiPreview.PreviewZoomPercent = pct;
        _isUpdatingUi = true;
        bool matched = false;
        for (int i = 0; i < PreviewZoomCombo.Items.Count; i++)
        {
            if (PreviewZoomCombo.Items[i] is ComboBoxItem ci)
            {
                var tag = ci.Tag?.ToString();
                if ((pct <= 0 && tag == "fit") || (double.TryParse(tag, out var v) && Math.Abs(v - pct) < 1))
                {
                    PreviewZoomCombo.SelectedIndex = i;
                    matched = true;
                    break;
                }
            }
        }
        if (!matched) PreviewZoomCombo.SelectedIndex = 0;
        _isUpdatingUi = false;
    }

    private void OnPreviewWheelZoom(int delta, bool isShift)
    {
        if (isShift && _selectedClip != null)
        {
            double factor = delta > 0 ? 1.06 : 1 / 1.06;
            double nx = Math.Clamp(_selectedClip.ScaleXPercent * factor, 10, 300);
            double ny = _selectedClip.LockAspectScale ? nx : Math.Clamp(_selectedClip.ScaleYPercent * factor, 10, 300);
            _selectedClip.ScaleXPercent = Math.Round(nx, 1);
            _selectedClip.ScaleYPercent = Math.Round(ny, 1);
            MarkDirty();
            RefreshInspector(_selectedClip);
            SyncPreviewLayers(forceSeek: false);
            return;
        }

        double current = MultiPreview.PreviewZoomPercent <= 0 ? 100.0 : MultiPreview.PreviewZoomPercent;
        double next = delta > 0 ? Math.Min(250, current + 15) : Math.Max(25, current - 15);
        SetPreviewZoomPercent(next);
    }

    private void ShowMediaBorderToggle_Click(object sender, RoutedEventArgs e)
    {
        MultiPreview.ShowMediaBorder = ShowMediaBorderToggle.IsChecked == true;
    }
    #endregion

    #region Clickable Timecode Jump & Playback Speed Popup
    private void TimecodeText_Click(object sender, MouseButtonEventArgs e)
    {
        TimecodeDisplayBorder.Visibility = Visibility.Collapsed;
        TimecodeInputBox.Visibility = Visibility.Visible;
        TimecodeInputBox.Text = MediaAsset.FormatTimePrecise(_playheadSeconds);
        TimecodeInputBox.SelectAll();
        TimecodeInputBox.Focus();
        e.Handled = true;
    }

    private void TimecodeInputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { CommitTimecodeJump(); e.Handled = true; }
        else if (e.Key == Key.Escape) { TimecodeInputBox.Visibility = Visibility.Collapsed; TimecodeDisplayBorder.Visibility = Visibility.Visible; e.Handled = true; }
    }

    private void TimecodeInputBox_LostFocus(object sender, RoutedEventArgs e) => CommitTimecodeJump();

    private void CommitTimecodeJump()
    {
        if (TimecodeInputBox.Visibility != Visibility.Visible) return;
        var text = TimecodeInputBox.Text.Trim();
        TimecodeInputBox.Visibility = Visibility.Collapsed;
        TimecodeDisplayBorder.Visibility = Visibility.Visible;

        if (ParseFlexibleTimecode(text, out var sec))
        {
            double max = Math.Max(0, TimelineCtrl.GetTotalTimelineDuration());
            double target = max > 0 ? Math.Clamp(sec, 0, max) : Math.Max(0, sec);
            _playheadSeconds = target;
            TimelineCtrl.PlayheadSeconds = target;
            TimecodeText.Text = MediaAsset.FormatTimePrecise(target);
            SyncPreviewLayers(forceSeek: true);
            SetStatus($"已跳转至 {MediaAsset.FormatTimePrecise(target)}");
        }
    }

    private static bool ParseFlexibleTimecode(string input, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(input)) return false;
        input = input.Replace('：', ':').Trim();
        var parts = input.Split(':');
        if (parts.Length == 1)
            return double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out seconds) && seconds >= 0;
        if (parts.Length == 2 && int.TryParse(parts[0], out var m) && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
        { seconds = m * 60.0 + s; return seconds >= 0; }
        if (parts.Length == 3 && int.TryParse(parts[0], out var h) && int.TryParse(parts[1], out var m3) && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var s3))
        { seconds = h * 3600.0 + m3 * 60.0 + s3; return seconds >= 0; }
        return false;
    }

    private void SpeedBadgeBtn_Click(object sender, RoutedEventArgs e)
    {
        CustomPlaybackSpeedBox.Text = _playbackSpeed.ToString("0.##", CultureInfo.InvariantCulture);
        SpeedPopup.IsOpen = !SpeedPopup.IsOpen;
    }

    private void SpeedPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && double.TryParse(btn.Tag?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var spd))
        { ApplyPlaybackSpeed(spd); SpeedPopup.IsOpen = false; }
    }

    private void ApplyCustomPlaybackSpeed_Click(object sender, RoutedEventArgs e)
    {
        if (double.TryParse(CustomPlaybackSpeedBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var spd))
        { ApplyPlaybackSpeed(spd); SpeedPopup.IsOpen = false; }
    }

    private void CustomPlaybackSpeedBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { ApplyCustomPlaybackSpeed_Click(sender, e); e.Handled = true; }
    }

    private void ApplyPlaybackSpeed(double speed)
    {
        _playbackSpeed = Math.Clamp(speed, 0.1, 8.0);
        _playbackBackward = false;
        MultiPreview.SetPlayDirectionAll(false);
        SpeedBadgeBtn.Content = $"{_playbackSpeed:0.##}x ▾";
        SyncPreviewLayers(forceSeek: false);
        SetStatus($"预览播放速度已设为 {_playbackSpeed:0.##}x");
    }
    #endregion

    private void ConfigureAutoSaveTimer()
    {
        _autoSaveTimer.Stop();
        if (!_settings.AutoSaveEnabled) return;
        _autoSaveTimer.Interval = TimeSpan.FromMinutes(Math.Clamp(_settings.AutoSaveIntervalMinutes, 1, 120));
        _autoSaveTimer.Start();
    }

    private async Task RunAutoBackupAsync(bool silent)
    {
        if (_tracks.Count == 0 && _mediaBin.Count == 0)
        {
            if (!silent) SetStatus("当前工程为空，无需备份");
            return;
        }
        try
        {
            await AppSettingsService.WriteAutoBackupAsync(BuildProjectData());
            SetStatus(silent ? $"已自动备份工程 · {DateTime.Now:HH:mm:ss}" : $"已手动备份工程（间隔：{_settings.AutoSaveIntervalMinutes} 分钟）");
        }
        catch (Exception ex)
        {
            if (!silent) ModernDialog.Show(this, "备份失败", ex.Message, DialogIconKind.Error);
        }
    }

    private async Task RestoreLatestAutoBackupAsync()
    {
        var path = AppSettingsService.GetLatestAutoBackupPath();
        if (path == null) return;
        await LoadProjectFromPathAsync(path, isRecovery: true);
    }

    private void RefreshShortcutHints()
    {
        string G(HotkeyAction a) => HotkeyService.ToDisplaySymbol(_hotkeys.GetBindingText(a));
        SelectToolBtn.Content = $"↖ 选择 ({G(HotkeyAction.SelectTool)})";
        RazorToolBtn.Content = $"✂ 剃刀 ({G(HotkeyAction.RazorTool)})";
        SnapToggle.Content = $"吸附 ({G(HotkeyAction.ToggleSnap)})";
        AutoFillGapToggle.Content = $"⇄ 自动填空 ({G(HotkeyAction.ToggleAutoFill)})";
        FitZoomBtn.Content = $"适配 ({G(HotkeyAction.FitZoom)})";
        OpenExportBtn.ToolTip = $"打开独立导出与压制设置窗口 ({G(HotkeyAction.OpenExport)})";
        SaveBtn.ToolTip = $"保存工程文件 ({G(HotkeyAction.SaveProject)})";
        ImportBtn.ToolTip = $"导入视频 / 图片(默认5秒) / 音频 / 字幕 ({G(HotkeyAction.ImportMedia)})";

        ShortcutHintBar.Text =
            $"{G(HotkeyAction.SelectTool)}选择 · {G(HotkeyAction.RazorTool)}剃刀 · {G(HotkeyAction.PlayPause)}播放 · " +
            $"{G(HotkeyAction.SplitAtPlayhead)}分割 · {G(HotkeyAction.CopySelected)}/{G(HotkeyAction.PasteAtPlayhead)}复制粘贴 · " +
            $"{G(HotkeyAction.AddMarker)}标记 · {G(HotkeyAction.FreezeFrame)}定格 · {G(HotkeyAction.Undo)}/{G(HotkeyAction.Redo)}撤销重做 · {G(HotkeyAction.OpenExport)}导出";
    }

    private void OnThemeChanged(bool isDark)
    {
        ThemeToggleBtn.Content = isDark ? "☀ 亮色" : "🌙 暗色";
        TimelineCtrl.ApplyTheme(isDark);
        if (!_suppressThemePersist)
        {
            _settings.IsDarkMode = isDark;
            AppSettingsService.Save(_settings);
        }
    }

    private void ToggleTheme_Click(object sender, RoutedEventArgs e) => ThemeManager.ApplyTheme(!ThemeManager.IsDarkMode);

    private void OpenExport_Click(object sender, RoutedEventArgs e)
    {
        string suggested = _mediaBin.FirstOrDefault() is MediaAsset first
            ? $"{Path.GetFileNameWithoutExtension(first.FileName)}_雀剪导出"
            : "雀剪导出";
        var dlg = new ExportDialog(_tracks, _assetsById, _baseline, _exportService, _settings, suggested, UpdateCacheButtonText) { Owner = this };
        dlg.ShowDialog();
        UpdateCacheButtonText();
        Activate();
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SettingsDialog(_settings, _hotkeys, () => RunAutoBackupAsync(silent: false), RestoreLatestAutoBackupAsync) { Owner = this };
        dlg.ShowDialog();
        ConfigureAutoSaveTimer();
        RefreshShortcutHints();
        Activate();
    }

    private void ClearCache_Click(object sender, RoutedEventArgs e)
    {
        var (bytes, count) = CacheService.GetCacheStats();
        if (bytes == 0 && count == 0)
        {
            ModernDialog.Show(this, "清理缓存", "当前没有需要清理的临时缓存文件。", DialogIconKind.Info);
            UpdateCacheButtonText();
            return;
        }
        if (!ModernDialog.Confirm(this, "确认清理缓存",
                $"检测到 {count} 个临时缓存文件，共占用 {MediaAsset.FormatBytes(bytes)}。\n清理不会删除原视频或导出成品。\n\n是否立即清理？",
                "立即清理", "取消", DialogIconKind.Question)) return;
        var (freed, deleted) = CacheService.ClearCache();
        UpdateCacheButtonText();
        ModernDialog.Show(this, "缓存清理完成", $"已清理 {deleted} 个缓存文件，释放空间 {MediaAsset.FormatBytes(freed)}。", DialogIconKind.Success);
    }

    private void UpdateCacheButtonText()
    {
        if (CacheCleanBtn != null) CacheCleanBtn.Content = CacheService.FormatCacheButtonText();
    }

    #region True Multi-Track Video + Audio Collection & Zero-Blocking High-FPS Render Tick
    private void CollectActiveLayersAt(double timelineSec, List<ActivePreviewLayer> output)
    {
        output.Clear();
        bool anySolo = false;
        for (int i = 0; i < _tracks.Count; i++)
            if (_tracks[i].Kind == TrackKind.Video && _tracks[i].IsSolo && !_tracks[i].IsHidden)
            { anySolo = true; break; }

        // Collect BOTTOM-TO-TOP (highest index -> index 0 topmost!)
        for (int i = _tracks.Count - 1; i >= 0; i--)
        {
            var tr = _tracks[i];
            if (tr.Kind != TrackKind.Video || tr.IsHidden || (anySolo && !tr.IsSolo)) continue;
            var clips = tr.Clips;
            for (int j = 0; j < clips.Count; j++)
            {
                var c = clips[j];
                if (timelineSec >= c.TimelineStart - 0.01 && timelineSec <= c.TimelineEnd + 0.01 &&
                    _assetsById.TryGetValue(c.AssetId, out var asset))
                {
                    output.Add(new ActivePreviewLayer(tr, c, asset, EvaluateEffectiveOpacity(c, timelineSec)));
                    break;
                }
            }
        }
    }

    private void CollectActiveAudioLayersAt(double timelineSec, List<ActiveAudioLayer> output)
    {
        output.Clear();
        bool anyAudioSolo = false;
        for (int i = 0; i < _tracks.Count; i++)
            if (_tracks[i].Kind == TrackKind.Audio && _tracks[i].IsSolo && !_tracks[i].IsMuted)
            { anyAudioSolo = true; break; }

        for (int i = 0; i < _tracks.Count; i++)
        {
            var tr = _tracks[i];
            if (tr.Kind != TrackKind.Audio || tr.IsMuted || (anyAudioSolo && !tr.IsSolo)) continue;
            var clips = tr.Clips;
            for (int j = 0; j < clips.Count; j++)
            {
                var c = clips[j];
                if (timelineSec >= c.TimelineStart - 0.01 && timelineSec <= c.TimelineEnd + 0.01 &&
                    _assetsById.TryGetValue(c.AssetId, out var asset))
                {
                    double fade = EvaluateAudioFadeFactor(c, timelineSec);
                    output.Add(new ActiveAudioLayer(tr, c, asset, c.VolumeDb, fade));
                    break;
                }
            }
        }
    }

    private static double EvaluateAudioFadeFactor(TimelineClip clip, double timelineSec)
    {
        double f = 1.0;
        double rel = timelineSec - clip.TimelineStart;
        double rem = clip.TimelineEnd - timelineSec;
        if (clip.FadeInSeconds > 0.01 && rel >= 0 && rel < clip.FadeInSeconds)
            f *= Math.Clamp(rel / clip.FadeInSeconds, 0, 1);
        if (clip.FadeOutSeconds > 0.01 && rem >= 0 && rem < clip.FadeOutSeconds)
            f *= Math.Clamp(rem / clip.FadeOutSeconds, 0, 1);
        return f;
    }

    private void SyncPreviewLayers(bool forceSeek, bool exactSeek = true)
    {
        CollectActiveLayersAt(_playheadSeconds, _layerBuffer);
        CollectActiveAudioLayersAt(_playheadSeconds, _audioLayerBuffer);

        MultiPreview.SyncLayers(
            _layerBuffer, _playheadSeconds, _isPlaying, _playbackSpeed, _playbackBackward,
            forceSeek, exactSeek);

        MultiPreview.SyncAudioLayers(
            _audioLayerBuffer, _playheadSeconds, _isPlaying, _playbackSpeed, _playbackBackward,
            VolumeSlider.Value, MuteBtn.IsChecked == true, forceSeek, exactSeek);
    }

    private void OnRenderTick(object? sender, EventArgs e)
    {
        double now = _appClock.Elapsed.TotalSeconds;
        double dt = _lastRenderTime > 0 ? Math.Clamp(now - _lastRenderTime, 0, 0.1) : 0;
        _lastRenderTime = now;

        CollectActiveLayersAt(_playheadSeconds, _layerBuffer);
        CollectActiveAudioLayersAt(_playheadSeconds, _audioLayerBuffer);

        if (_isPlaying)
        {
            if (_layerBuffer.Count > 0 || _audioLayerBuffer.Count > 0)
            {
                double dir = _playbackBackward ? -1.0 : 1.0;
                _playheadSeconds += dt * _playbackSpeed * dir;

                double totalDur = TimelineCtrl.GetTotalTimelineDuration();
                if (!_playbackBackward && _playheadSeconds >= totalDur && totalDur > 0.1)
                {
                    _playheadSeconds = totalDur;
                    SetPlaying(false);
                }
                else if (_playheadSeconds < 0)
                {
                    _playheadSeconds = 0;
                    SetPlaying(false);
                }

                // Re-sync players ~25Hz while keeping smooth 120–200 FPS playhead interpolation
                if (now - _lastMpvPollTime >= 0.04)
                {
                    _lastMpvPollTime = now;
                    SyncPreviewLayers(forceSeek: false, exactSeek: false);
                    var refClip = _audioLayerBuffer.FirstOrDefault().Clip ?? _layerBuffer.LastOrDefault(l => !l.Asset.IsImage).Clip;
                    if (refClip != null)
                    {
                        double mpvPos = MultiPreview.GetPrimaryTimePos();
                        double mpvTl = refClip.SourceToTimelineTime(mpvPos);
                        if (Math.Abs(mpvTl - _playheadSeconds) > 0.10 && mpvPos > 0.01)
                            _playheadSeconds = mpvTl;
                    }
                }
            }
            else
            {
                double totalDur = TimelineCtrl.GetTotalTimelineDuration();
                _playheadSeconds += dt * _playbackSpeed * (_playbackBackward ? -1.0 : 1.0);
                if (_playheadSeconds >= totalDur || _playheadSeconds < 0)
                {
                    _playheadSeconds = Math.Clamp(_playheadSeconds, 0, totalDur);
                    SetPlaying(false);
                }
            }

            TimelineCtrl.PlayheadSeconds = _playheadSeconds;
            TimecodeText.Text = MediaAsset.FormatTimePrecise(_playheadSeconds);
        }

        // ALWAYS present finished background video frames with zero UI-thread blocking (~0.2ms memcpy)!
        if (_layerBuffer.Count > 0)
            MultiPreview.PresentReadyFrames(_layerBuffer);

        UpdateVuMeters(now, dt);

        if (now - _lastTelemetryUpdate >= 0.5)
        {
            _lastTelemetryUpdate = now;
            var dec = MultiPreview.GetActiveHwdec();
            var vfps = MultiPreview.GetVideoFps();
            DecoderTelemetryText.Text = vfps > 0 ? $"{dec} · {vfps:0.#}fps" : dec;
        }
    }

    private void UpdateVuMeters(double now, double dt)
    {
        if (TransportVuFill == null) return;
        double targetPeak = 0.0;
        bool muted = MuteBtn?.IsChecked == true;
        double master = muted ? 0.0 : (VolumeSlider?.Value ?? 85.0) / 100.0;

        if (_isPlaying && master > 0.001)
        {
            for (int i = 0; i < _audioLayerBuffer.Count; i++)
            {
                var al = _audioLayerBuffer[i];
                if (al.EffectiveGainDb <= -59.5) continue;
                if (al.Asset.WaveformPeaksByStream.TryGetValue(al.Clip.SourceStreamIndex, out var peaks) && peaks.Length > 0)
                {
                    double srcT = al.Clip.TimelineToSourceTime(_playheadSeconds);
                    int idx = Math.Clamp((int)(srcT / Math.Max(0.01, al.Asset.WaveformBucketSeconds)), 0, peaks.Length - 1);
                    double gainLin = Math.Pow(10.0, al.EffectiveGainDb / 20.0);
                    double val = peaks[idx] * gainLin * al.FadeFactor01 * master;
                    targetPeak = Math.Max(targetPeak, val);
                }
            }
        }
        else if (now < _vuPreviewPulseUntil && master > 0.001)
        {
            // While user drags dB slider paused, briefly show estimated level feedback
            targetPeak = _vuPreviewDb <= -59.5 ? 0.0 : Math.Clamp(0.32 * Math.Pow(10.0, _vuPreviewDb / 20.0) * master, 0, 1.3);
        }

        double clamped = Math.Clamp(targetPeak, 0.0, 1.25);
        if (clamped >= _vuSmoothedLevel)
            _vuSmoothedLevel = clamped; // Instant attack
        else
            _vuSmoothedLevel = Math.Max(0.0, _vuSmoothedLevel - dt * 2.8); // Smooth ballistic decay

        double norm = Math.Clamp(_vuSmoothedLevel, 0.0, 1.0);
        TransportVuFill.Width = 42.0 * norm;

        if (InspectorVuFill != null && InspectorVuTrack != null && InspectorVuDbText != null)
        {
            double trackW = Math.Max(20, InspectorVuTrack.ActualWidth - 2);
            InspectorVuFill.Width = trackW * norm;
            if (_vuSmoothedLevel <= 0.002)
            {
                InspectorVuDbText.Text = "-∞ dB";
            }
            else
            {
                double dbfs = 20.0 * Math.Log10(_vuSmoothedLevel);
                InspectorVuDbText.Text = _vuSmoothedLevel > 1.0 ? $"CLIP +{dbfs:0.0} dB" : $"{dbfs:0.0} dB";
            }
        }
    }

    private static double EvaluateEffectiveOpacity(TimelineClip clip, double timelineSec)
    {
        double op = Math.Clamp(clip.OpacityPercent, 0, 100);
        double rel = timelineSec - clip.TimelineStart;
        double rem = clip.TimelineEnd - timelineSec;
        if (clip.VideoFadeInSeconds > 0.01 && rel >= 0 && rel < clip.VideoFadeInSeconds)
            op *= Math.Clamp(rel / clip.VideoFadeInSeconds, 0, 1);
        if (clip.VideoFadeOutSeconds > 0.01 && rem >= 0 && rem < clip.VideoFadeOutSeconds)
            op *= Math.Clamp(rem / clip.VideoFadeOutSeconds, 0, 1);
        return op;
    }

    private void OnPlayheadScrubbedThrottled(double timelineSec)
    {
        _playheadSeconds = timelineSec;
        TimecodeText.Text = MediaAsset.FormatTimePrecise(timelineSec);
        double now = _appClock.Elapsed.TotalSeconds;
        if (now - _lastScrubSeekTime < 0.025) return;
        _lastScrubSeekTime = now;
        // Fast KEYFRAME-ONLY seek while dragging -> buttery smooth even on 2GB+ MP4s!
        SyncPreviewLayers(forceSeek: true, exactSeek: false);
    }

    private void OnScrubEnded() => SyncPreviewLayers(forceSeek: true, exactSeek: true);
    #endregion

    #region Import & Baseline Check
    private async void ImportMedia_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择要导入的视频、图片、音频或字幕文件",
            Multiselect = true,
            Filter = "所有支持媒体|*.mp4;*.mkv;*.mov;*.avi;*.flv;*.webm;*.ts;*.m2ts;*.wmv;*.m4v;*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.tif;*.tiff;*.mp3;*.wav;*.flac;*.aac;*.m4a;*.opus;*.ogg;*.srt;*.ass;*.ssa;*.vtt|" +
                     "视频文件|*.mp4;*.mkv;*.mov;*.avi;*.flv;*.webm;*.ts;*.m2ts;*.wmv;*.m4v|" +
                     "图片文件（默认5秒）|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.tif;*.tiff|" +
                     "音频文件|*.mp3;*.wav;*.flac;*.aac;*.m4a;*.opus;*.ogg|" +
                     "字幕文件|*.srt;*.ass;*.ssa;*.vtt|" +
                     "所有文件|*.*"
        };
        bool? ok = dlg.ShowDialog(this);
        Activate();
        if (ok == true && dlg.FileNames.Length > 0)
            await ImportFilesAsync(dlg.FileNames, addToTimeline: true);
    }

    private async Task ImportFilesAsync(string[] filePaths, bool addToTimeline)
    {
        foreach (var path in filePaths)
        {
            if (!File.Exists(path)) continue;
            try
            {
                SetStatus($"正在解析媒体流：{Path.GetFileName(path)} ...");
                var asset = await MediaProbeService.ProbeAsync(path);

                var primaryVideo = asset.PrimaryVideo;
                if (primaryVideo != null && !asset.IsImage && _baseline != null && _baseline.CheckMismatch(primaryVideo, out var reason))
                {
                    asset.IsMismatchWithBaseline = true;
                    asset.MismatchReason = reason;
                    var proceed = ModernDialog.Confirm(this, "视频参数不一致提醒",
                        $"新导入视频与当前画布设定不一致：\n\n【画布】{_baseline.Summary}\n【新视频】{primaryVideo.Width}×{primaryVideo.Height} @ {primaryVideo.Fps:0.##} fps\n差异：{reason}\n\n是否继续导入？",
                        "继续导入", "取消导入", DialogIconKind.Warning);
                    Activate();
                    if (!proceed) continue;
                }

                _mediaBin.Add(asset);
                _assetsById[asset.Id] = asset;
                AssetCountText.Text = _mediaBin.Count.ToString();
                UpdateMediaBinEmptyHint();
                MarkDirty();

                TimelineClip? addedClip = addToTimeline ? AddAssetToTimeline(asset, recordUndo: true) : null;
                if (addedClip != null && _selectedClip == null)
                {
                    addedClip.IsSelected = true;
                    _selectedClip = addedClip;
                    RefreshInspector(addedClip);
                    MultiPreview.SetSelectedClip(addedClip, asset);
                    TimelineCtrl.FitToContent();
                }

                _ = LoadAssetPreviewMetadataAsync(asset);
                SetStatus($"已导入：{asset.FileName}（{asset.StreamBadge} · {asset.DurationText}）");
            }
            catch (Exception ex)
            {
                ModernDialog.Show(this, "导入失败", $"文件：{path}\n\n{ex.Message}", DialogIconKind.Error);
                Activate();
            }
        }

        UpdateTotalDurationText();
        SyncScrollBarsFromTimeline();
        TimelineCtrl.RequestRedraw();
        SyncPreviewLayers(forceSeek: true);
    }

    private async Task LoadAssetPreviewMetadataAsync(MediaAsset asset)
    {
        if (asset.IsImage) return;
        try
        {
            var tasks = new List<Task>();
            var primaryVideo = asset.PrimaryVideo;
            if (primaryVideo != null)
            {
                tasks.Add(Task.Run(async () =>
                {
                    var kfs = await MediaProbeService.ExtractKeyframesAsync(asset.FilePath, primaryVideo.Index);
                    await Dispatcher.InvokeAsync(() => { asset.Keyframes = kfs; TimelineCtrl.RequestRedraw(); });
                }));
                tasks.Add(Task.Run(async () =>
                {
                    var thumbs = await MediaPreviewGenerator.ExtractThumbnailsAsync(asset, maxCount: 22, thumbHeight: 68);
                    await Dispatcher.InvokeAsync(() =>
                    {
                        asset.Thumbnails = thumbs;
                        asset.NotifyThumbnailsUpdated();
                        TimelineCtrl.RequestRedraw();
                        UpdateCacheButtonText();
                    });
                }));
            }
            foreach (var aStream in asset.AudioStreams.ToList())
            {
                int idx = aStream.Index;
                tasks.Add(Task.Run(async () =>
                {
                    var peaks = await MediaPreviewGenerator.ExtractWaveformPeaksAsync(asset.FilePath, idx, asset.WaveformBucketSeconds);
                    await Dispatcher.InvokeAsync(() =>
                    {
                        asset.WaveformPeaksByStream[idx] = peaks;
                        TimelineCtrl.InvalidateWaveformCache();
                        TimelineCtrl.RequestRedraw();
                    });
                }));
            }
            await Task.WhenAll(tasks);
        }
        catch { }
    }

    private TimelineClip? AddAssetToTimeline(MediaAsset asset, bool recordUndo)
        => AddAssetToTimelineAt(asset, null, null, recordUndo);

    private TimelineClip? AddAssetToTimelineAt(MediaAsset asset, double? dropTime, int? preferredTrackIndex, bool recordUndo)
    {
        if (recordUndo)
        {
            _undo.PushUndo(TimelineSnapshot.Capture(_tracks, _playheadSeconds, $"导入 {asset.FileName}", _markers));
            UpdateUndoRedoButtons();
        }
        MarkDirty();

        // Lock default canvas resolution & FPS to the FIRST video placed onto the timeline!
        if (!asset.IsImage && asset.PrimaryVideo != null)
        {
            if (_firstVideoBaseline == null)
            {
                _firstVideoBaseline = new ProjectBaseline
                {
                    SourceFileName = asset.FileName,
                    Width = asset.PrimaryVideo.Width,
                    Height = asset.PrimaryVideo.Height,
                    Fps = asset.PrimaryVideo.Fps
                };
            }
            if (_baseline == null)
            {
                _baseline = new ProjectBaseline
                {
                    SourceFileName = asset.FileName,
                    Width = asset.PrimaryVideo.Width,
                    Height = asset.PrimaryVideo.Height,
                    Fps = asset.PrimaryVideo.Fps
                };
                BaselineText.Text = _baseline.Summary;
                MultiPreview.SetProjectCanvasResolution(_baseline.Width, _baseline.Height);
            }
        }

        double desiredStart = dropTime.HasValue ? Math.Max(0, dropTime.Value) : GetAppendTime(asset);
        string linkGroup = Guid.NewGuid().ToString("N");
        var videoStreams = asset.VideoStreams.ToList();
        var audioStreams = asset.AudioStreams.ToList();
        var subStreams = asset.SubtitleStreams.ToList();

        TimelineTrack? preferredTrack = null;
        if (preferredTrackIndex.HasValue && preferredTrackIndex.Value >= 0 && preferredTrackIndex.Value < _tracks.Count)
        {
            var cand = _tracks[preferredTrackIndex.Value];
            if (!cand.IsLocked) preferredTrack = cand;
        }

        double FindNonOverlappingStart(TimelineTrack tr, double target, double dur)
        {
            var list = tr.Clips.OrderBy(c => c.TimelineStart).ToList();
            bool Overlaps(double s)
            {
                double e = s + dur;
                for (int i = 0; i < list.Count; i++)
                    if (s < list[i].TimelineEnd - 0.002 && e > list[i].TimelineStart + 0.002) return true;
                return false;
            }
            if (!Overlaps(target)) return target;
            foreach (var st in list)
            {
                if (st.TimelineEnd >= target - 0.002 && !Overlaps(st.TimelineEnd))
                    return st.TimelineEnd;
            }
            return list.Count > 0 ? list[^1].TimelineEnd : target;
        }

        TimelineClip? firstClip = null;
        double actualAnchor = desiredStart;
        int vOrder = 0;
        foreach (var vs in videoStreams)
        {
            TimelineTrack tr = (vOrder == 0 && preferredTrack?.Kind == TrackKind.Video)
                ? preferredTrack
                : EnsureVideoTrackFromBottom(vOrder, BuildTrackName("视频", vs), vs.DisplaySummary);

            double dur = Math.Max(0.1, asset.Duration);
            double clipStart = vOrder == 0
                ? FindNonOverlappingStart(tr, desiredStart, dur)
                : FindNonOverlappingStart(tr, actualAnchor, dur);
            if (vOrder == 0) actualAnchor = clipStart;

            var clip = new TimelineClip
            {
                AssetId = asset.Id, SourceStreamIndex = vs.Index, SourceTypeRelativeIndex = vs.TypeRelativeIndex,
                TrackId = tr.Id, LinkGroupId = asset.IsImage ? "" : linkGroup,
                Label = Path.GetFileNameWithoutExtension(asset.FileName),
                TimelineStart = clipStart, SourceIn = 0, SourceOut = dur,
                ColorHex = asset.IsImage ? ImagePalette[vOrder % ImagePalette.Length] : VideoPalette[vOrder % VideoPalette.Length]
            };
            tr.Clips.Add(clip);
            tr.Clips.Sort((a, b) => a.TimelineStart.CompareTo(b.TimelineStart));
            firstClip ??= clip;
            vOrder++;
        }

        int aOrder = 0;
        foreach (var aus in audioStreams)
        {
            TimelineTrack tr = (videoStreams.Count == 0 && aOrder == 0 && preferredTrack?.Kind == TrackKind.Audio)
                ? preferredTrack
                : EnsureTrackAtOrdinal(TrackKind.Audio, aOrder, BuildTrackName("音频", aus), aus.DisplaySummary);
            double dur = Math.Max(0.1, asset.Duration);
            double target = videoStreams.Count > 0 ? actualAnchor : (dropTime.HasValue ? desiredStart : GetTrackEndTime(tr));
            double clipStart = FindNonOverlappingStart(tr, target, dur);
            var aClip = new TimelineClip
            {
                AssetId = asset.Id, SourceStreamIndex = aus.Index, SourceTypeRelativeIndex = aus.TypeRelativeIndex,
                TrackId = tr.Id, LinkGroupId = videoStreams.Count > 0 ? linkGroup : "",
                Label = string.IsNullOrWhiteSpace(aus.Title) ? $"{Path.GetFileNameWithoutExtension(asset.FileName)} [{aus.Language}]" : aus.Title,
                TimelineStart = clipStart, SourceIn = 0, SourceOut = dur,
                ColorHex = AudioPalette[aOrder % AudioPalette.Length]
            };
            tr.Clips.Add(aClip);
            tr.Clips.Sort((a, b) => a.TimelineStart.CompareTo(b.TimelineStart));
            firstClip ??= aClip;
            aOrder++;
        }

        int sOrder = 0;
        foreach (var ss in subStreams)
        {
            var tr = EnsureTrackAtOrdinal(TrackKind.Subtitle, sOrder, BuildTrackName("字幕", ss), ss.DisplaySummary);
            double dur = Math.Max(0.5, asset.Duration);
            double target = videoStreams.Count > 0 ? actualAnchor : (dropTime ?? 0);
            tr.Clips.Add(new TimelineClip
            {
                AssetId = asset.Id, SourceStreamIndex = ss.Index, SourceTypeRelativeIndex = ss.TypeRelativeIndex,
                TrackId = tr.Id, LinkGroupId = videoStreams.Count > 0 ? linkGroup : "",
                Label = string.IsNullOrWhiteSpace(ss.Title) ? $"字幕 [{ss.Language}]" : ss.Title,
                TimelineStart = FindNonOverlappingStart(tr, target, dur), SourceIn = 0, SourceOut = dur,
                ColorHex = SubPalette[sOrder % SubPalette.Length]
            });
            tr.Clips.Sort((a, b) => a.TimelineStart.CompareTo(b.TimelineStart));
            sOrder++;
        }

        SortTracksByKind();
        TimelineCtrl.RequestRedraw();
        return firstClip;
    }

    private TimelineTrack EnsureVideoTrackFromBottom(int bottomOrdinal, string defaultName, string subLabel)
    {
        var videos = _tracks.Where(t => t.Kind == TrackKind.Video).ToList();
        int idxFromBottom = videos.Count - 1 - bottomOrdinal;
        if (idxFromBottom >= 0 && idxFromBottom < videos.Count)
        {
            if (string.IsNullOrWhiteSpace(videos[idxFromBottom].SubLabel))
                videos[idxFromBottom].SubLabel = subLabel;
            return videos[idxFromBottom];
        }
        var tr = new TimelineTrack { Name = defaultName, SubLabel = subLabel, Kind = TrackKind.Video, Height = 68 };
        _tracks.Insert(0, tr);
        return tr;
    }

    private static string BuildTrackName(string prefix, MediaStreamInfo st)
    {
        if (!string.IsNullOrWhiteSpace(st.Title)) return st.Title;
        var lang = string.IsNullOrWhiteSpace(st.Language) || st.Language == "und" ? "" : $" ({st.Language})";
        return $"{prefix}{st.TypeRelativeIndex + 1}{lang}";
    }

    private TimelineTrack EnsureTrackAtOrdinal(TrackKind kind, int ordinal, string defaultName, string subLabel)
    {
        var matching = _tracks.Where(t => t.Kind == kind).ToList();
        if (ordinal < matching.Count)
        {
            if (string.IsNullOrWhiteSpace(matching[ordinal].SubLabel)) matching[ordinal].SubLabel = subLabel;
            return matching[ordinal];
        }
        var tr = new TimelineTrack { Name = defaultName, SubLabel = subLabel, Kind = kind, Height = kind == TrackKind.Subtitle ? 48 : 60 };
        _tracks.Add(tr);
        return tr;
    }

    private void SortTracksByKind()
    {
        var videos = _tracks.Where(t => t.Kind == TrackKind.Video).ToList();
        var audios = _tracks.Where(t => t.Kind == TrackKind.Audio).ToList();
        var subs = _tracks.Where(t => t.Kind == TrackKind.Subtitle).ToList();
        _tracks.Clear();
        _tracks.AddRange(videos);
        _tracks.AddRange(audios);
        _tracks.AddRange(subs);
    }

    private double GetAppendTime(MediaAsset asset)
    {
        if (asset.PrimaryVideo != null)
        {
            double maxEnd = 0;
            for (int i = 0; i < _tracks.Count; i++)
            {
                if (_tracks[i].Kind != TrackKind.Video) continue;
                var clips = _tracks[i].Clips;
                for (int j = 0; j < clips.Count; j++)
                    if (clips[j].TimelineEnd > maxEnd) maxEnd = clips[j].TimelineEnd;
            }
            return maxEnd;
        }
        return 0;
    }

    private static double GetTrackEndTime(TimelineTrack tr)
    {
        double max = 0;
        for (int i = 0; i < tr.Clips.Count; i++)
            if (tr.Clips[i].TimelineEnd > max) max = tr.Clips[i].TimelineEnd;
        return max;
    }

    private void AddSelectedAssetToTimeline_Click(object sender, RoutedEventArgs e)
    {
        if (MediaBinList.SelectedItem is MediaAsset asset)
        {
            AddAssetToTimeline(asset, recordUndo: true);
            UpdateTotalDurationText();
            SyncScrollBarsFromTimeline();
            SyncPreviewLayers(forceSeek: true);
        }
    }

    private void ClearMediaBin_Click(object sender, RoutedEventArgs e)
    {
        if (_mediaBin.Count == 0 && _tracks.Count == 0) return;
        if (!ModernDialog.Confirm(this, "清空确认", "确定清空素材库和时间轴吗？（不会删除硬盘原文件）", "确认清空", "取消", DialogIconKind.Question)) return;

        SetPlaying(false);
        MultiPreview.StopAll();
        _mediaBin.Clear();
        _assetsById.Clear();
        _tracks.Clear();
        _markers.Clear();
        _undo.Clear();
        _baseline = null;
        _firstVideoBaseline = null;
        TimelineCtrl.FixedCanvasDuration = null;
        _selectedClip = null;
        _currentProjectPath = string.Empty;
        _playheadSeconds = 0;

        AssetCountText.Text = "0";
        BaselineText.Text = "自动（首个拖入为准）";
        TimecodeText.Text = "00:00:00.000";
        UpdateMediaBinEmptyHint();
        RefreshInspector(null);
        MultiPreview.SetSelectedClip(null, null);
        MultiPreview.SetProjectCanvasResolution(1920, 1080);
        UpdateUndoRedoButtons();
        UpdateTotalDurationText();
        SyncScrollBarsFromTimeline();
        TimelineCtrl.PlayheadSeconds = 0;
        TimelineCtrl.InvalidateWaveformCache();
        TimelineCtrl.RequestRedraw();
        ClearDirty();
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            await ImportFilesAsync(files, addToTimeline: true);
    }
    #endregion

    #region Inspector (Blend Mode, Crop, Transform, Opacity, Fades, Speed<->Duration, Audio dB)
    private List<TimelineClip> GetLinkedAudioClips(TimelineClip clip)
    {
        var track = _tracks.FirstOrDefault(t => t.Id == clip.TrackId);
        if (track?.Kind == TrackKind.Audio) return new List<TimelineClip> { clip };
        if (string.IsNullOrWhiteSpace(clip.LinkGroupId)) return new List<TimelineClip>();
        return _tracks.Where(t => t.Kind == TrackKind.Audio).SelectMany(t => t.Clips).Where(c => c.LinkGroupId == clip.LinkGroupId).ToList();
    }

    private List<TimelineClip> GetSpeedLinkedClips(TimelineClip clip)
    {
        if (TimelineCtrl.LinkedEditEnabled && !string.IsNullOrWhiteSpace(clip.LinkGroupId))
            return _tracks.SelectMany(t => t.Clips).Where(c => c.LinkGroupId == clip.LinkGroupId).ToList();
        return new List<TimelineClip> { clip };
    }

    private void RefreshInspector(TimelineClip? clip)
    {
        if (InspectorEmptyCard == null || InspectorContentPanel == null) return;
        if (clip == null || !_assetsById.TryGetValue(clip.AssetId, out var asset))
        {
            InspectorEmptyCard.Visibility = Visibility.Visible;
            InspectorContentPanel.Visibility = Visibility.Collapsed;
            SelectedClipKindBadge.Visibility = Visibility.Collapsed;
            return;
        }

        _isUpdatingInspector = true;
        InspectorEmptyCard.Visibility = Visibility.Collapsed;
        InspectorContentPanel.Visibility = Visibility.Visible;
        SelectedClipKindBadge.Visibility = Visibility.Visible;

        var track = _tracks.FirstOrDefault(t => t.Id == clip.TrackId);
        bool isVideoOrImage = track?.Kind == TrackKind.Video;
        bool isImage = asset.IsImage;
        var audioTargets = GetLinkedAudioClips(clip);
        bool hasAudio = audioTargets.Count > 0;

        SelectedClipKindText.Text = isImage ? "图片" : track?.Kind switch { TrackKind.Video => "视频", TrackKind.Audio => "音频", _ => "字幕" };
        InspectorClipTitle.Text = clip.Label;
        var resText = asset.PrimaryVideo != null ? $"{asset.PrimaryVideo.Width}×{asset.PrimaryVideo.Height}" : "";
        InspectorClipMeta.Text = isImage
            ? $"静态图片 · {resText} · 当前 {clip.Duration:0.00}s"
            : $"原区间 {clip.SourceSpan:0.00}s · 时间轴 {clip.Duration:0.00}s" + (string.IsNullOrEmpty(resText) ? "" : $" · {resText}");

        TransformCard.Visibility = isVideoOrImage ? Visibility.Visible : Visibility.Collapsed;
        if (isVideoOrImage)
        {
            BlendModeCombo.SelectedIndex = (int)clip.BlendMode;
            FitContainBtn.IsChecked = !clip.FitCover;
            FitCoverBtn.IsChecked = clip.FitCover;

            LockAspectScaleCheck.IsChecked = clip.LockAspectScale;
            ScaleUniformRow.Visibility = clip.LockAspectScale ? Visibility.Visible : Visibility.Collapsed;
            ScaleSplitPanel.Visibility = clip.LockAspectScale ? Visibility.Collapsed : Visibility.Visible;

            ScaleSlider.Value = Math.Clamp(clip.ScaleXPercent, 10, 300);
            ScaleBox.Text = clip.ScaleXPercent.ToString("0.#", CultureInfo.InvariantCulture);
            ScaleXSlider.Value = Math.Clamp(clip.ScaleXPercent, 10, 300);
            ScaleXBox.Text = clip.ScaleXPercent.ToString("0.#", CultureInfo.InvariantCulture);
            ScaleYSlider.Value = Math.Clamp(clip.ScaleYPercent, 10, 300);
            ScaleYBox.Text = clip.ScaleYPercent.ToString("0.#", CultureInfo.InvariantCulture);

            PosXSlider.Value = Math.Clamp(clip.PositionXPercent, -100, 100);
            PosXBox.Text = clip.PositionXPercent.ToString("0.#", CultureInfo.InvariantCulture);
            PosYSlider.Value = Math.Clamp(clip.PositionYPercent, -100, 100);
            PosYBox.Text = clip.PositionYPercent.ToString("0.#", CultureInfo.InvariantCulture);

            CropTopSlider.Value = Math.Clamp(clip.CropTopPercent, 0, 49);
            CropTopBox.Text = clip.CropTopPercent.ToString("0.#", CultureInfo.InvariantCulture);
            CropBottomSlider.Value = Math.Clamp(clip.CropBottomPercent, 0, 49);
            CropBottomBox.Text = clip.CropBottomPercent.ToString("0.#", CultureInfo.InvariantCulture);
            CropLeftSlider.Value = Math.Clamp(clip.CropLeftPercent, 0, 49);
            CropLeftBox.Text = clip.CropLeftPercent.ToString("0.#", CultureInfo.InvariantCulture);
            CropRightSlider.Value = Math.Clamp(clip.CropRightPercent, 0, 49);
            CropRightBox.Text = clip.CropRightPercent.ToString("0.#", CultureInfo.InvariantCulture);

            double rotNorm = Math.Clamp(clip.RotationDegrees, -180, 180);
            RotationSlider.Value = rotNorm;
            RotationBox.Text = rotNorm.ToString("0.#", CultureInfo.InvariantCulture);
            FlipHBtn.IsChecked = clip.FlipHorizontal;
            FlipVBtn.IsChecked = clip.FlipVertical;

            OpacitySlider.Value = Math.Clamp(clip.OpacityPercent, 0, 100);
            OpacityBox.Text = clip.OpacityPercent.ToString("0.#", CultureInfo.InvariantCulture);
            VideoFadeInBox.Text = clip.VideoFadeInSeconds.ToString("0.##", CultureInfo.InvariantCulture);
            VideoFadeOutBox.Text = clip.VideoFadeOutSeconds.ToString("0.##", CultureInfo.InvariantCulture);
        }

        SpeedDurationCard.Visibility = track?.Kind != TrackKind.Subtitle ? Visibility.Visible : Visibility.Collapsed;
        SpeedRow.Visibility = isImage ? Visibility.Collapsed : Visibility.Visible;
        SpeedDurationHint.Text = isImage
            ? "图片素材默认 5 秒，也可直接在时间轴左右边缘自由拖拽拉长或缩短。"
            : $"原素材长度 {clip.SourceSpan:0.00}s — 速度与时长双向换算，输入负数自动切换倒放。";
        ClipReverseCheck.IsChecked = clip.IsReversed;
        double signedSpeed = clip.IsReversed ? -clip.SpeedPercent : clip.SpeedPercent;
        double signedDur = clip.IsReversed ? -clip.Duration : clip.Duration;
        ClipSpeedSlider.Value = Math.Clamp(signedSpeed, -400, 400);
        ClipSpeedBox.Text = signedSpeed.ToString("0.#", CultureInfo.InvariantCulture);
        ClipDurationBox.Text = signedDur.ToString("0.00", CultureInfo.InvariantCulture);

        AudioCard.Visibility = hasAudio ? Visibility.Visible : Visibility.Collapsed;
        if (hasAudio)
        {
            var refA = audioTargets[0];
            GainDbSlider.Value = Math.Clamp(refA.VolumeDb, -60, 24);
            GainDbBox.Text = refA.VolumeDb.ToString("0.#", CultureInfo.InvariantCulture);
            UpdateGainDbBadge(refA.VolumeDb);
            FadeInBox.Text = refA.FadeInSeconds.ToString("0.##", CultureInfo.InvariantCulture);
            FadeOutBox.Text = refA.FadeOutSeconds.ToString("0.##", CultureInfo.InvariantCulture);
        }

        _isUpdatingInspector = false;
    }

    private void UpdateGainDbBadge(double db)
    {
        if (GainDbBadgeText == null) return;
        GainDbBadgeText.Text = db <= -59.5 ? "-∞ 静音" : (db > 0 ? $"+{db:0.0} dB" : $"{db:0.0} dB");
    }

    private void InspectorEditStarted(object sender, MouseButtonEventArgs e) { if (_selectedClip != null) _pendingInspectorUndo = true; }

    private void ConsumeInspectorUndo(string desc)
    {
        if (_pendingInspectorUndo)
        {
            _pendingInspectorUndo = false;
            _undo.PushUndo(TimelineSnapshot.Capture(_tracks, _playheadSeconds, desc));
            UpdateUndoRedoButtons();
        }
    }

    private void BlendModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingInspector || _selectedClip == null || BlendModeCombo?.SelectedItem is not ComboBoxItem item) return;
        if (Enum.TryParse<ClipBlendMode>(item.Tag?.ToString(), out var mode))
        {
            _undo.PushUndo(TimelineSnapshot.Capture(_tracks, _playheadSeconds, "切换混合模式"));
            UpdateUndoRedoButtons();
            _selectedClip.BlendMode = mode;
            MarkDirty();
            SyncPreviewLayers(forceSeek: false);
        }
    }

    private void CropSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingInspector || _selectedClip == null) return;
        ConsumeInspectorUndo("调整画面裁剪");
        _isUpdatingInspector = true;
        _selectedClip.CropTopPercent = Math.Round(CropTopSlider.Value, 1);
        _selectedClip.CropBottomPercent = Math.Round(CropBottomSlider.Value, 1);
        _selectedClip.CropLeftPercent = Math.Round(CropLeftSlider.Value, 1);
        _selectedClip.CropRightPercent = Math.Round(CropRightSlider.Value, 1);
        CropTopBox.Text = _selectedClip.CropTopPercent.ToString("0.#", CultureInfo.InvariantCulture);
        CropBottomBox.Text = _selectedClip.CropBottomPercent.ToString("0.#", CultureInfo.InvariantCulture);
        CropLeftBox.Text = _selectedClip.CropLeftPercent.ToString("0.#", CultureInfo.InvariantCulture);
        CropRightBox.Text = _selectedClip.CropRightPercent.ToString("0.#", CultureInfo.InvariantCulture);
        _isUpdatingInspector = false;
        MarkDirty();
        SyncPreviewLayers(forceSeek: false);
    }

    private void CropBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingInspector || _selectedClip == null) return;
        _isUpdatingInspector = true;
        if (double.TryParse(CropTopBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var t))
        { _selectedClip.CropTopPercent = Math.Clamp(t, 0, 49); CropTopSlider.Value = _selectedClip.CropTopPercent; }
        if (double.TryParse(CropBottomBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var b))
        { _selectedClip.CropBottomPercent = Math.Clamp(b, 0, 49); CropBottomSlider.Value = _selectedClip.CropBottomPercent; }
        if (double.TryParse(CropLeftBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var l))
        { _selectedClip.CropLeftPercent = Math.Clamp(l, 0, 49); CropLeftSlider.Value = _selectedClip.CropLeftPercent; }
        if (double.TryParse(CropRightBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var r))
        { _selectedClip.CropRightPercent = Math.Clamp(r, 0, 49); CropRightSlider.Value = _selectedClip.CropRightPercent; }
        _isUpdatingInspector = false;
        MarkDirty();
        SyncPreviewLayers(forceSeek: false);
    }

    private void ClearCrop_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedClip == null) return;
        _undo.PushUndo(TimelineSnapshot.Capture(_tracks, _playheadSeconds, "清除裁剪"));
        UpdateUndoRedoButtons();
        _selectedClip.CropTopPercent = _selectedClip.CropBottomPercent = _selectedClip.CropLeftPercent = _selectedClip.CropRightPercent = 0;
        MarkDirty();
        RefreshInspector(_selectedClip);
        SyncPreviewLayers(forceSeek: false);
    }

    private void FitMode_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedClip == null) return;
        bool cover = ReferenceEquals(sender, FitCoverBtn);
        _undo.PushUndo(TimelineSnapshot.Capture(_tracks, _playheadSeconds, "切换缩放适配模式"));
        UpdateUndoRedoButtons();
        FitContainBtn.IsChecked = !cover;
        FitCoverBtn.IsChecked = cover;
        _selectedClip.FitCover = cover;
        MarkDirty();
        SyncPreviewLayers(forceSeek: false);
    }

    private void LockAspectScale_Changed(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingInspector || _selectedClip == null) return;
        bool locked = LockAspectScaleCheck.IsChecked == true;
        _selectedClip.LockAspectScale = locked;
        if (locked) _selectedClip.ScaleYPercent = _selectedClip.ScaleXPercent;
        ScaleUniformRow.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
        ScaleSplitPanel.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
        MarkDirty();
        RefreshInspector(_selectedClip);
        SyncPreviewLayers(forceSeek: false);
    }

    private void TransformSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingInspector || _selectedClip == null) return;
        ConsumeInspectorUndo("调整画面缩放/位置");
        _isUpdatingInspector = true;
        if (_selectedClip.LockAspectScale)
        {
            double s = Math.Round(ScaleSlider.Value, 1);
            _selectedClip.ScaleXPercent = _selectedClip.ScaleYPercent = s;
            ScaleBox.Text = ScaleXBox.Text = ScaleYBox.Text = s.ToString("0.#", CultureInfo.InvariantCulture);
            ScaleXSlider.Value = ScaleYSlider.Value = s;
        }
        _selectedClip.PositionXPercent = Math.Round(PosXSlider.Value, 1);
        _selectedClip.PositionYPercent = Math.Round(PosYSlider.Value, 1);
        PosXBox.Text = _selectedClip.PositionXPercent.ToString("0.#", CultureInfo.InvariantCulture);
        PosYBox.Text = _selectedClip.PositionYPercent.ToString("0.#", CultureInfo.InvariantCulture);
        _isUpdatingInspector = false;
        MarkDirty();
        SyncPreviewLayers(forceSeek: false);
    }

    private void TransformBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingInspector || _selectedClip == null) return;
        _isUpdatingInspector = true;
        if (_selectedClip.LockAspectScale && double.TryParse(ScaleBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var sc))
        {
            sc = Math.Clamp(sc, 10, 300);
            _selectedClip.ScaleXPercent = _selectedClip.ScaleYPercent = sc;
            ScaleSlider.Value = sc;
        }
        if (double.TryParse(PosXBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var px))
        { _selectedClip.PositionXPercent = Math.Clamp(px, -100, 100); PosXSlider.Value = _selectedClip.PositionXPercent; }
        if (double.TryParse(PosYBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var py))
        { _selectedClip.PositionYPercent = Math.Clamp(py, -100, 100); PosYSlider.Value = _selectedClip.PositionYPercent; }
        _isUpdatingInspector = false;
        MarkDirty();
        SyncPreviewLayers(forceSeek: false);
    }

    private void ScaleXYSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingInspector || _selectedClip == null) return;
        ConsumeInspectorUndo("单独调整长宽缩放");
        _isUpdatingInspector = true;
        _selectedClip.ScaleXPercent = Math.Round(ScaleXSlider.Value, 1);
        _selectedClip.ScaleYPercent = Math.Round(ScaleYSlider.Value, 1);
        ScaleXBox.Text = _selectedClip.ScaleXPercent.ToString("0.#", CultureInfo.InvariantCulture);
        ScaleYBox.Text = _selectedClip.ScaleYPercent.ToString("0.#", CultureInfo.InvariantCulture);
        _isUpdatingInspector = false;
        MarkDirty();
        SyncPreviewLayers(forceSeek: false);
    }

    private void ScaleXYBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingInspector || _selectedClip == null) return;
        _isUpdatingInspector = true;
        if (double.TryParse(ScaleXBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var sx))
        { _selectedClip.ScaleXPercent = Math.Clamp(sx, 10, 300); ScaleXSlider.Value = _selectedClip.ScaleXPercent; }
        if (double.TryParse(ScaleYBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var sy))
        { _selectedClip.ScaleYPercent = Math.Clamp(sy, 10, 300); ScaleYSlider.Value = _selectedClip.ScaleYPercent; }
        _isUpdatingInspector = false;
        MarkDirty();
        SyncPreviewLayers(forceSeek: false);
    }

    private void RotationSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingInspector || _selectedClip == null) return;
        ConsumeInspectorUndo("旋转画面角度");
        _selectedClip.RotationDegrees = Math.Round(RotationSlider.Value, 1);
        _isUpdatingInspector = true;
        RotationBox.Text = _selectedClip.RotationDegrees.ToString("0.#", CultureInfo.InvariantCulture);
        _isUpdatingInspector = false;
        MarkDirty();
        SyncPreviewLayers(forceSeek: false);
    }

    private void RotationBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingInspector || _selectedClip == null) return;
        if (double.TryParse(RotationBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var deg))
        {
            _selectedClip.RotationDegrees = Math.Clamp(deg, -180.0, 180.0);
            _isUpdatingInspector = true;
            RotationSlider.Value = _selectedClip.RotationDegrees;
            _isUpdatingInspector = false;
            MarkDirty();
            SyncPreviewLayers(forceSeek: false);
        }
    }

    private void Flip_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedClip == null) return;
        _undo.PushUndo(TimelineSnapshot.Capture(_tracks, _playheadSeconds, "翻转画面镜像"));
        UpdateUndoRedoButtons();
        _selectedClip.FlipHorizontal = FlipHBtn.IsChecked == true;
        _selectedClip.FlipVertical = FlipVBtn.IsChecked == true;
        MarkDirty();
        SyncPreviewLayers(forceSeek: false);
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingInspector || _selectedClip == null) return;
        ConsumeInspectorUndo("调整不透明度");
        _selectedClip.OpacityPercent = Math.Round(OpacitySlider.Value, 1);
        _isUpdatingInspector = true; OpacityBox.Text = _selectedClip.OpacityPercent.ToString("0.#", CultureInfo.InvariantCulture); _isUpdatingInspector = false;
        MarkDirty();
        SyncPreviewLayers(forceSeek: false);
    }

    private void OpacityBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingInspector || _selectedClip == null) return;
        if (double.TryParse(OpacityBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var op))
        {
            _selectedClip.OpacityPercent = Math.Clamp(op, 0, 100);
            _isUpdatingInspector = true; OpacitySlider.Value = _selectedClip.OpacityPercent; _isUpdatingInspector = false;
            MarkDirty();
            SyncPreviewLayers(forceSeek: false);
        }
    }

    private void VideoFadeBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingInspector || _selectedClip == null) return;
        _selectedClip.VideoFadeInSeconds = double.TryParse(VideoFadeInBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var fi) ? Math.Clamp(fi, 0, 60) : 0;
        _selectedClip.VideoFadeOutSeconds = double.TryParse(VideoFadeOutBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var fo) ? Math.Clamp(fo, 0, 60) : 0;
        MarkDirty();
        SyncPreviewLayers(forceSeek: false);
    }

    private void ResetTransform_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedClip == null) return;
        _undo.PushUndo(TimelineSnapshot.Capture(_tracks, _playheadSeconds, "重置画面变换"));
        UpdateUndoRedoButtons();
        _selectedClip.LockAspectScale = true;
        _selectedClip.ScaleXPercent = _selectedClip.ScaleYPercent = 100.0;
        _selectedClip.PositionXPercent = _selectedClip.PositionYPercent = 0.0;
        _selectedClip.CropTopPercent = _selectedClip.CropBottomPercent = _selectedClip.CropLeftPercent = _selectedClip.CropRightPercent = 0.0;
        _selectedClip.BlendMode = ClipBlendMode.Normal;
        _selectedClip.FitCover = false;
        _selectedClip.RotationDegrees = 0;
        _selectedClip.FlipHorizontal = _selectedClip.FlipVertical = false;
        _selectedClip.OpacityPercent = 100.0;
        _selectedClip.VideoFadeInSeconds = _selectedClip.VideoFadeOutSeconds = 0.0;
        MarkDirty();
        RefreshInspector(_selectedClip);
        SyncPreviewLayers(forceSeek: false);
    }

    private void ApplyTransformAll_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedClip == null) return;
        _undo.PushUndo(TimelineSnapshot.Capture(_tracks, _playheadSeconds, "变换应用到全部视频"));
        UpdateUndoRedoButtons();
        foreach (var c in _tracks.Where(t => t.Kind == TrackKind.Video).SelectMany(t => t.Clips))
        {
            c.LockAspectScale = _selectedClip.LockAspectScale;
            c.ScaleXPercent = _selectedClip.ScaleXPercent; c.ScaleYPercent = _selectedClip.ScaleYPercent;
            c.PositionXPercent = _selectedClip.PositionXPercent; c.PositionYPercent = _selectedClip.PositionYPercent;
            c.CropTopPercent = _selectedClip.CropTopPercent; c.CropBottomPercent = _selectedClip.CropBottomPercent;
            c.CropLeftPercent = _selectedClip.CropLeftPercent; c.CropRightPercent = _selectedClip.CropRightPercent;
            c.BlendMode = _selectedClip.BlendMode;
            c.FitCover = _selectedClip.FitCover; c.RotationDegrees = _selectedClip.RotationDegrees;
            c.FlipHorizontal = _selectedClip.FlipHorizontal; c.FlipVertical = _selectedClip.FlipVertical;
            c.OpacityPercent = _selectedClip.OpacityPercent;
            c.VideoFadeInSeconds = _selectedClip.VideoFadeInSeconds; c.VideoFadeOutSeconds = _selectedClip.VideoFadeOutSeconds;
        }
        MarkDirty();
        SyncPreviewLayers(forceSeek: false);
        SetStatus("已将当前画面变换/裁剪/混合模式应用到所有视频与图片片段");
    }

    private void ApplySignedClipSpeed(double signedSpeedPercent)
    {
        if (_selectedClip == null || (_assetsById.TryGetValue(_selectedClip.AssetId, out var a) && a.IsImage)) return;
        bool rev = signedSpeedPercent < 0;
        double mag = Math.Clamp(Math.Abs(signedSpeedPercent), 10.0, 800.0);
        double effectiveSigned = rev ? -mag : mag;

        foreach (var c in GetSpeedLinkedClips(_selectedClip))
        {
            c.IsReversed = rev;
            c.SpeedPercent = mag;
            TimelineCtrl.ResolveOverlapsAfterResize(c);
        }

        _isUpdatingInspector = true;
        ClipReverseCheck.IsChecked = rev;
        ClipSpeedSlider.Value = Math.Clamp(effectiveSigned, -400, 400);
        ClipSpeedBox.Text = effectiveSigned.ToString("0.#", CultureInfo.InvariantCulture);
        ClipDurationBox.Text = (rev ? -_selectedClip.Duration : _selectedClip.Duration).ToString("0.00", CultureInfo.InvariantCulture);
        InspectorClipMeta.Text = $"原区间 {_selectedClip.SourceSpan:0.00}s · 时间轴 {_selectedClip.Duration:0.00}s" + (rev ? " · 倒放" : "");
        _isUpdatingInspector = false;
        MarkDirty();
        UpdateTotalDurationText();
        SyncScrollBarsFromTimeline();
        TimelineCtrl.RequestRedraw();
        SyncPreviewLayers(forceSeek: false);
    }

    private void ClipReverse_Changed(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingInspector || _selectedClip == null) return;
        _undo.PushUndo(TimelineSnapshot.Capture(_tracks, _playheadSeconds, "切换片段倒放", _markers));
        UpdateUndoRedoButtons();
        bool rev = ClipReverseCheck.IsChecked == true;
        double mag = Math.Clamp(_selectedClip.SpeedPercent, 10.0, 800.0);
        ApplySignedClipSpeed(rev ? -mag : mag);
    }

    private void ToggleReverseSelectedClips()
    {
        var selected = TimelineCtrl.GetSelectedClips();
        if (selected.Count == 0) return;
        _undo.PushUndo(TimelineSnapshot.Capture(_tracks, _playheadSeconds, "切换片段倒放", _markers));
        UpdateUndoRedoButtons();
        foreach (var c in selected) c.IsReversed = !c.IsReversed;
        MarkDirty();
        RefreshInspector(_selectedClip);
        TimelineCtrl.RequestRedraw();
        SyncPreviewLayers(forceSeek: false);
        SetStatus("已切换选中片段的倒放状态");
    }

    private void ClipSpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingInspector || _selectedClip == null) return;
        ConsumeInspectorUndo("调整片段速度/倒放");
        double v = Math.Round(ClipSpeedSlider.Value, 1);
        if (v > -10 && v < 10) v = v < 0 ? -10 : 10;
        ApplySignedClipSpeed(v);
    }

    private void ClipSpeedBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingInspector || _selectedClip == null) return;
        var text = ClipSpeedBox.Text.Trim();
        if (text is "-" or "" or "+" or "-0") return;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct) && Math.Abs(pct) >= 1)
            ApplySignedClipSpeed(pct);
    }

    private void ApplySignedClipDuration(double signedDurationSec)
    {
        if (_selectedClip == null || !_assetsById.TryGetValue(_selectedClip.AssetId, out var asset)) return;
        if (asset.IsImage)
        {
            double durImg = Math.Clamp(Math.Abs(signedDurationSec), 0.1, 3600.0);
            _selectedClip.SourceIn = 0; _selectedClip.SourceOut = durImg; _selectedClip.SpeedPercent = 100.0; _selectedClip.IsReversed = false;
            TimelineCtrl.ResolveOverlapsAfterResize(_selectedClip);
        }
        else
        {
            bool rev = signedDurationSec < 0;
            double dur = Math.Clamp(Math.Abs(signedDurationSec), 0.1, 3600.0);
            double newSpeedMag = Math.Clamp((_selectedClip.SourceSpan / dur) * 100.0, 10.0, 800.0);
            double signedSpeed = rev ? -newSpeedMag : newSpeedMag;

            foreach (var c in GetSpeedLinkedClips(_selectedClip))
            {
                c.IsReversed = rev;
                c.SpeedPercent = newSpeedMag;
                TimelineCtrl.ResolveOverlapsAfterResize(c);
            }
            _isUpdatingInspector = true;
            ClipReverseCheck.IsChecked = rev;
            ClipSpeedSlider.Value = Math.Clamp(signedSpeed, -400, 400);
            ClipSpeedBox.Text = signedSpeed.ToString("0.#", CultureInfo.InvariantCulture);
            InspectorClipMeta.Text = $"原区间 {_selectedClip.SourceSpan:0.00}s · 时间轴 {_selectedClip.Duration:0.00}s" + (rev ? " · 倒放" : "");
            _isUpdatingInspector = false;
        }
        MarkDirty();
        UpdateTotalDurationText();
        SyncScrollBarsFromTimeline();
        TimelineCtrl.RequestRedraw();
        SyncPreviewLayers(forceSeek: false);
    }

    private void ClipDurationBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingInspector || _selectedClip == null) return;
        var text = ClipDurationBox.Text.Trim();
        if (text is "-" or "" or "+" or "-0") return;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var dur) && Math.Abs(dur) >= 0.1)
            ApplySignedClipDuration(dur);
    }

    private void GainDbSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingInspector || _selectedClip == null) return;
        ConsumeInspectorUndo("调整音频音量分贝");
        ApplyGainDb(Math.Round(GainDbSlider.Value, 1));
    }

    private void GainDbBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingInspector || _selectedClip == null) return;
        if (double.TryParse(GainDbBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var db)) ApplyGainDb(Math.Clamp(db, -60.0, 24.0));
    }

    private void ApplyGainDb(double db)
    {
        if (_selectedClip == null) return;
        db = Math.Clamp(db, -60.0, 24.0);
        foreach (var ac in GetLinkedAudioClips(_selectedClip)) ac.VolumeDb = db;
        _vuPreviewDb = db;
        _vuPreviewPulseUntil = _appClock.Elapsed.TotalSeconds + 0.65;
        _isUpdatingInspector = true;
        GainDbSlider.Value = db;
        GainDbBox.Text = db.ToString("0.#", CultureInfo.InvariantCulture);
        UpdateGainDbBadge(db);
        _isUpdatingInspector = false;
        MarkDirty();
        SyncPreviewLayers(forceSeek: false);
    }

    private void FadeBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingInspector || _selectedClip == null) return;
        double fi = double.TryParse(FadeInBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var a) ? Math.Clamp(a, 0, 60) : 0;
        double fo = double.TryParse(FadeOutBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var b) ? Math.Clamp(b, 0, 60) : 0;
        foreach (var ac in GetLinkedAudioClips(_selectedClip)) { ac.FadeInSeconds = fi; ac.FadeOutSeconds = fo; }
        MarkDirty();
    }
    #endregion

    #region Transport Controls
    private void SetPlaying(bool play)
    {
        _isPlaying = play;
        TimelineCtrl.IsPlaying = play;
        PlayPauseBtn.Content = play ? "⏸ 暂停" : "▶ 播放";
        if (play)
        {
            double total = TimelineCtrl.GetTotalTimelineDuration();
            if (total <= 0.05) { _isPlaying = false; TimelineCtrl.IsPlaying = false; PlayPauseBtn.Content = "▶ 播放"; return; }
            if (_playheadSeconds >= total - 0.02) _playheadSeconds = 0;
            _lastMpvPollTime = _appClock.Elapsed.TotalSeconds;
            SyncPreviewLayers(forceSeek: true);
        }
        else
        {
            MultiPreview.SetPausedAll(true);
            SyncPreviewLayers(forceSeek: false);
        }
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        _playbackBackward = false;
        MultiPreview.SetPlayDirectionAll(false);
        SetPlaying(!_isPlaying);
    }

    private void PrevFrame_Click(object sender, RoutedEventArgs e)
    {
        SetPlaying(false);
        MultiPreview.FrameBackStepAll();
        SyncPlayheadFromPrimaryAfterDelay();
    }

    private void NextFrame_Click(object sender, RoutedEventArgs e)
    {
        SetPlaying(false);
        MultiPreview.FrameStepAll();
        SyncPlayheadFromPrimaryAfterDelay();
    }

    private void PrevKeyframe_Click(object sender, RoutedEventArgs e) => JumpKeyframe(forward: false);
    private void NextKeyframe_Click(object sender, RoutedEventArgs e) => JumpKeyframe(forward: true);

    private void JumpKeyframe(bool forward)
    {
        CollectActiveLayersAt(_playheadSeconds, _layerBuffer);
        var top = _layerBuffer.LastOrDefault(l => !l.Asset.IsImage && l.Asset.Keyframes.Count > 0);
        if (top.Clip == null) return;

        double srcPos = top.Clip.TimelineToSourceTime(_playheadSeconds);
        double targetSrc = forward
            ? top.Asset.Keyframes.FirstOrDefault(k => k > srcPos + 0.03)
            : top.Asset.Keyframes.LastOrDefault(k => k < srcPos - 0.03);
        if (targetSrc <= 0 && !forward) targetSrc = top.Asset.Keyframes.First();
        if (targetSrc >= top.Clip.SourceIn && targetSrc <= top.Clip.SourceOut)
        {
            double tl = top.Clip.SourceToTimelineTime(targetSrc);
            _playheadSeconds = tl;
            TimelineCtrl.PlayheadSeconds = tl;
            TimecodeText.Text = MediaAsset.FormatTimePrecise(tl);
            SyncPreviewLayers(forceSeek: true);
        }
    }

    private async void SyncPlayheadFromPrimaryAfterDelay()
    {
        await Task.Delay(35);
        CollectActiveLayersAt(_playheadSeconds, _layerBuffer);
        CollectActiveAudioLayersAt(_playheadSeconds, _audioLayerBuffer);
        var refClip = _audioLayerBuffer.FirstOrDefault().Clip ?? _layerBuffer.LastOrDefault(l => !l.Asset.IsImage).Clip;
        if (refClip != null)
        {
            double mpvPos = MultiPreview.GetPrimaryTimePos();
            if (mpvPos >= 0)
            {
                _playheadSeconds = refClip.SourceToTimelineTime(mpvPos);
                TimelineCtrl.PlayheadSeconds = _playheadSeconds;
                TimecodeText.Text = MediaAsset.FormatTimePrecise(_playheadSeconds);
            }
        }
    }

    private void GpuDecode_Click(object sender, RoutedEventArgs e)
    {
        GpuDecodeBtn.IsChecked = true;
        CpuDecodeBtn.IsChecked = false;
        MultiPreview.SetHardwareDecoding(true);
        SetStatus("已实时切换为 GPU 硬解 (d3d11va-copy)");
    }

    private void CpuDecode_Click(object sender, RoutedEventArgs e)
    {
        GpuDecodeBtn.IsChecked = false;
        CpuDecodeBtn.IsChecked = true;
        MultiPreview.SetHardwareDecoding(false);
        SetStatus("已实时切换为 CPU 软解");
    }

    private void MutePreview_Click(object sender, RoutedEventArgs e)
    {
        bool muted = MuteBtn.IsChecked == true;
        MultiPreview.SetMute(muted);
        MuteBtn.Content = muted ? "🔇" : "🔊";
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isUpdatingUi && MultiPreview != null)
            SyncPreviewLayers(forceSeek: false);
    }

    private void CanvasSettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new CanvasSettingsDialog(_baseline, _firstVideoBaseline) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            _baseline = new ProjectBaseline
            {
                SourceFileName = _baseline?.SourceFileName ?? "自定义画布",
                Width = dlg.CanvasWidth,
                Height = dlg.CanvasHeight,
                Fps = dlg.CanvasFps,
                CustomDurationSeconds = dlg.CustomDurationSeconds,
                IsCustom = true
            };
            BaselineText.Text = _baseline.Summary;
            MultiPreview.SetProjectCanvasResolution(_baseline.Width, _baseline.Height);
            TimelineCtrl.FixedCanvasDuration = _baseline.CustomDurationSeconds;
            MarkDirty();
            UpdateTotalDurationText();
            SyncScrollBarsFromTimeline();
            SyncPreviewLayers(forceSeek: false);
            SetStatus($"画布已更新：{_baseline.Summary}");
        }
        Activate();
    }

    private void ShowGuidesToggle_Click(object sender, RoutedEventArgs e)
    {
        MultiPreview.ShowCompositionGuides = ShowGuidesToggle.IsChecked == true;
    }

    private void ShowGuidesToggle_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        OpenGridStyleDialog();
    }

    private void OpenGridStyleDialog()
    {
        ShowGuidesToggle.IsChecked = true;
        MultiPreview.ShowCompositionGuides = true;

        bool prevDashed = _settings.GridDashed;
        string prevColor = _settings.GridColorHex;
        double prevOpacity = _settings.GridOpacity;
        double prevThickness = _settings.GridThickness;

        var dlg = new GridStyleDialog(prevDashed, prevColor, prevOpacity, prevThickness) { Owner = this };
        dlg.OnLiveStyleChanged = (dashed, hex, opacity, thickness) =>
        {
            MultiPreview.ApplyGridStyle(dashed, hex, opacity, thickness);
            _settings.GridDashed = dashed;
            _settings.GridColorHex = hex;
            _settings.GridOpacity = opacity;
            _settings.GridThickness = thickness;
        };
        dlg.ShowDialog();
        AppSettingsService.Save(_settings);
        Activate();
    }

    private void CenterPosition_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedClip == null || !_assetsById.TryGetValue(_selectedClip.AssetId, out var asset)) return;
        _undo.PushUndo(TimelineSnapshot.Capture(_tracks, _playheadSeconds, "画面位置居中", _markers));
        UpdateUndoRedoButtons();
        double cw = _baseline?.Width > 0 ? _baseline.Width : 1920;
        double ch = _baseline?.Height > 0 ? _baseline.Height : 1080;
        var (px, py) = MultiLayerPreviewControl.ComputeCenteredPositionPercent(_selectedClip, asset, cw, ch);
        _selectedClip.PositionXPercent = px;
        _selectedClip.PositionYPercent = py;
        MarkDirty();
        RefreshInspector(_selectedClip);
        SyncPreviewLayers(forceSeek: false);
        SetStatus("已将画面可视区域居中到画布正中心");
    }

    private void InspectorSlider_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Slider slider || _selectedClip == null) return;
        if (!double.TryParse(slider.Tag?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var defVal)) return;
        _undo.PushUndo(TimelineSnapshot.Capture(_tracks, _playheadSeconds, "滑块双击复位", _markers));
        UpdateUndoRedoButtons();
        slider.Value = defVal;
        e.Handled = true;
    }

    private void OnPreviewContextAction(string actionTag)
    {
        switch (actionTag)
        {
            case "center": CenterPosition_Click(this, new RoutedEventArgs()); break;
            case "fit_contain": FitMode_Click(FitContainBtn, new RoutedEventArgs()); break;
            case "fit_cover": FitMode_Click(FitCoverBtn, new RoutedEventArgs()); break;
            case "flip_h": FlipHBtn.IsChecked = !(FlipHBtn.IsChecked == true); Flip_Click(FlipHBtn, new RoutedEventArgs()); break;
            case "flip_v": FlipVBtn.IsChecked = !(FlipVBtn.IsChecked == true); Flip_Click(FlipVBtn, new RoutedEventArgs()); break;
            case "clear_crop": ClearCrop_Click(this, new RoutedEventArgs()); break;
            case "freeze": _ = FreezeCurrentFrameAsync(); break;
            case "reset": ResetTransform_Click(this, new RoutedEventArgs()); break;
        }
    }

    private async void Snapshot_Click(object sender, RoutedEventArgs e)
    {
        CollectActiveLayersAt(_playheadSeconds, _layerBuffer);
        if (_layerBuffer.Count == 0 && _tracks.All(t => t.Clips.Count == 0))
        {
            ModernDialog.Show(this, "截帧提示", "当前时间轴没有可截取的画面。", DialogIconKind.Info);
            return;
        }
        int canvasW = _baseline?.Width > 0 ? _baseline.Width : 1920;
        int canvasH = _baseline?.Height > 0 ? _baseline.Height : 1080;
        var ts = TimeSpan.FromSeconds(Math.Max(0, _playheadSeconds));
        string tsTag = $"{(int)ts.TotalHours:D2}{ts.Minutes:D2}{ts.Seconds:D2}_{ts.Milliseconds:D3}";
        var dlg = new SaveFileDialog
        {
            Title = "保存画布合成帧截图",
            Filter = "PNG 无损图片|*.png|JPG 图片|*.jpg",
            FileName = $"雀剪画布_{canvasW}x{canvasH}_{tsTag}.png"
        };
        bool? ok = dlg.ShowDialog(this);
        Activate();
        if (ok != true) return;
        try
        {
            SetStatus($"正在合成并导出画布帧 ({canvasW}×{canvasH}) ...");
            await _exportService.CaptureCanvasSnapshotAsync(_layerBuffer.ToList(), _playheadSeconds, canvasW, canvasH, dlg.FileName);
            SetStatus($"画布截帧完成：{Path.GetFileName(dlg.FileName)}");
            bool openFolder = ModernDialog.Confirm(
                this,
                "画布截帧成功",
                $"完整画布截图（{canvasW}×{canvasH}）已保存至：\n{dlg.FileName}\n\n是否立即打开所在文件夹并选中该图片？",
                confirmText: "打开保存位置",
                cancelText: "关闭",
                icon: DialogIconKind.Success);
            if (openFolder && File.Exists(dlg.FileName))
                Process.Start("explorer.exe", $"/select,\"{dlg.FileName}\"");
        }
        catch (Exception ex) { ModernDialog.Show(this, "截帧失败", ex.Message, DialogIconKind.Error); }
    }
    #endregion

    #region Timeline Toolbar, Logarithmic Zoom & Undo/Redo
    private double SliderValueToPps(double val)
    {
        double minPps = Math.Max(0.01, TimelineCtrl.GetEffectiveMinPixelsPerSecond());
        return minPps * Math.Pow(TimelineCtrl.MaxZoomPps / minPps, Math.Clamp(val / 100.0, 0, 1));
    }

    private double PpsToSliderValue(double pps)
    {
        double minPps = Math.Max(0.01, TimelineCtrl.GetEffectiveMinPixelsPerSecond());
        double clamped = Math.Clamp(pps, minPps, TimelineCtrl.MaxZoomPps);
        return 100.0 * Math.Log(clamped / minPps) / Math.Max(0.0001, Math.Log(TimelineCtrl.MaxZoomPps / minPps));
    }

    private void SelectTool_Click(object sender, RoutedEventArgs e)
    { SelectToolBtn.IsChecked = true; RazorToolBtn.IsChecked = false; TimelineCtrl.CurrentTool = EditTool.Select; TimelineCtrl.UpdateCursorForTool(); }

    private void RazorTool_Click(object sender, RoutedEventArgs e)
    { SelectToolBtn.IsChecked = false; RazorToolBtn.IsChecked = true; TimelineCtrl.CurrentTool = EditTool.Razor; TimelineCtrl.UpdateCursorForTool(); }

    private void TimelineOption_Click(object sender, RoutedEventArgs e)
    {
        TimelineCtrl.SnapEnabled = SnapToggle.IsChecked == true;
        TimelineCtrl.AutoFillGapEnabled = AutoFillGapToggle.IsChecked == true;
        TimelineCtrl.LinkedEditEnabled = LinkedEditToggle.IsChecked == true;
        TimelineCtrl.ShowKeyframes = ShowKeyframesToggle.IsChecked == true;
        TimelineCtrl.ShowWaveforms = ShowWaveformsToggle.IsChecked == true;
        TimelineCtrl.ShowThumbnails = ShowThumbsToggle.IsChecked == true;
        TimelineCtrl.RequestRedraw();
    }

    private void CloseAllGaps_Click(object sender, RoutedEventArgs e) => TimelineCtrl.CloseAllGaps();
    private void DeleteSelected_Click(object sender, RoutedEventArgs e) => TimelineCtrl.DeleteSelectedClips();

    private void Undo_Click(object sender, RoutedEventArgs e)
    {
        var prev = _undo.Undo(TimelineSnapshot.Capture(_tracks, _playheadSeconds, "", _markers));
        if (prev != null) RestoreSnapshot(prev);
    }

    private void Redo_Click(object sender, RoutedEventArgs e)
    {
        var next = _undo.Redo(TimelineSnapshot.Capture(_tracks, _playheadSeconds, "", _markers));
        if (next != null) RestoreSnapshot(next);
    }

    private void RestoreSnapshot(TimelineSnapshot snap)
    {
        _tracks.Clear();
        _tracks.AddRange(snap.RestoreTracks());
        _markers.Clear();
        _markers.AddRange(snap.RestoreMarkers());
        TimelineCtrl.BindMarkers(_markers);
        _playheadSeconds = snap.PlayheadSeconds;
        _selectedClip = TimelineCtrl.GetPrimarySelectedClip();
        MediaAsset? sa = null;
        if (_selectedClip != null) _assetsById.TryGetValue(_selectedClip.AssetId, out sa);
        MultiPreview.SetSelectedClip(_selectedClip, sa);
        TimelineCtrl.PlayheadSeconds = _playheadSeconds;
        TimecodeText.Text = MediaAsset.FormatTimePrecise(_playheadSeconds);
        TimelineCtrl.InvalidateWaveformCache();
        TimelineCtrl.RequestRedraw();
        SyncScrollBarsFromTimeline();
        RefreshInspector(_selectedClip);
        UpdateUndoRedoButtons();
        UpdateTotalDurationText();
        SyncPreviewLayers(forceSeek: true);
    }

    private void UpdateUndoRedoButtons() { UndoBtn.IsEnabled = _undo.CanUndo; RedoBtn.IsEnabled = _undo.CanRedo; }

    private void AddVideoTrack_Click(object sender, RoutedEventArgs e)
    {
        int n = _tracks.Count(t => t.Kind == TrackKind.Video) + 1;
        _tracks.Insert(0, new TimelineTrack { Name = $"视频{n}", Kind = TrackKind.Video, Height = 68 });
        SortTracksByKind();
        MarkDirty();
        TimelineCtrl.RequestRedraw();
        SyncScrollBarsFromTimeline();
    }

    private void AddAudioTrack_Click(object sender, RoutedEventArgs e)
    {
        int n = _tracks.Count(t => t.Kind == TrackKind.Audio) + 1;
        _tracks.Add(new TimelineTrack { Name = $"音频{n}", Kind = TrackKind.Audio, Height = 60 });
        SortTracksByKind();
        MarkDirty();
        TimelineCtrl.RequestRedraw();
        SyncScrollBarsFromTimeline();
    }

    private void AddSubTrack_Click(object sender, RoutedEventArgs e)
    {
        int n = _tracks.Count(t => t.Kind == TrackKind.Subtitle) + 1;
        _tracks.Add(new TimelineTrack { Name = $"字幕{n}", Kind = TrackKind.Subtitle, Height = 48 });
        SortTracksByKind();
        MarkDirty();
        TimelineCtrl.RequestRedraw();
        SyncScrollBarsFromTimeline();
    }

    private void ZoomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isUpdatingUi && TimelineCtrl != null)
            TimelineCtrl.PixelsPerSecond = SliderValueToPps(ZoomSlider.Value);
    }

    private void FitZoom_Click(object sender, RoutedEventArgs e) => TimelineCtrl.FitToContent();

    private void RenameTrack(TimelineTrack track)
    {
        var dlg = new RenameDialog(track.Name) { Owner = this };
        if (dlg.ShowDialog() == true) { track.Name = dlg.NewName; MarkDirty(); TimelineCtrl.RequestRedraw(); }
        Activate();
    }

    private async Task ExtractTrackAsync(TimelineTrack track)
    {
        var clip = track.Clips.FirstOrDefault();
        if (clip == null || !_assetsById.TryGetValue(clip.AssetId, out var asset))
        { ModernDialog.Show(this, "抽轨提示", "该轨道当前没有可提取的媒体片段。", DialogIconKind.Info); return; }
        var stream = asset.Streams.FirstOrDefault(s => s.Index == clip.SourceStreamIndex);
        if (stream == null) return;
        var ext = ExportService.GetRecommendedTrackExtension(stream);
        var dlg = new SaveFileDialog { Title = $"单独抽取轨道：{track.Name}", FileName = $"{Path.GetFileNameWithoutExtension(asset.FileName)}_{track.Name}{ext}", Filter = $"推荐格式 (*{ext})|*{ext}|所有文件|*.*" };
        bool? ok = dlg.ShowDialog(this);
        Activate();
        if (ok != true) return;
        try
        {
            await _exportService.ExtractTrackAsync(asset, stream, dlg.FileName);
            ModernDialog.Show(this, "抽轨成功", $"轨道「{track.Name}」已无损抽取至：\n{dlg.FileName}", DialogIconKind.Success);
        }
        catch (Exception ex) { ModernDialog.Show(this, "抽轨失败", ex.Message, DialogIconKind.Error); }
    }

    private void UpdateTotalDurationText() => TotalDurationText.Text = $" / {MediaAsset.FormatTimePrecise(TimelineCtrl.GetTotalTimelineDuration())}";
    #endregion

    #region Project Save / Open (.qjproj) & Unsaved Close Protection
    #region Freeze Frame & Timeline Markers
    private async void FreezeFrame_Click(object sender, RoutedEventArgs e) => await FreezeCurrentFrameAsync();

    private async Task FreezeCurrentFrameAsync()
    {
        // Find topmost visible video clip under playhead
        TimelineClip? targetClip = null;
        MediaAsset? targetAsset = null;
        foreach (var tr in _tracks.Where(t => t.Kind == TrackKind.Video && !t.IsHidden))
        {
            var c = tr.Clips.FirstOrDefault(x => _playheadSeconds >= x.TimelineStart && _playheadSeconds <= x.TimelineEnd);
            if (c != null && _assetsById.TryGetValue(c.AssetId, out var a) && !a.IsImage)
            {
                targetClip = c;
                targetAsset = a;
                break;
            }
        }

        if (targetClip == null || targetAsset == null)
        {
            SetStatus("当前播放头处没有可定格的视频画面");
            return;
        }

        try
        {
            double srcTime = targetClip.TimelineToSourceTime(_playheadSeconds);
            string dir = Path.Combine(AppSettingsService.GetAppDataDir(), "Cache", "FreezeFrames");
            Directory.CreateDirectory(dir);
            string pngPath = Path.Combine(dir, $"定格_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");

            var ffmpeg = ToolPathResolver.GetFfmpegPath();
            var args = $"-y -hide_banner -loglevel error -ss {srcTime.ToString("0.###", CultureInfo.InvariantCulture)} -i \"{targetAsset.FilePath}\" -frames:v 1 \"{pngPath}\"";
            var psi = new ProcessStartInfo(ffmpeg, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            using var proc = Process.Start(psi);
            if (proc != null) await proc.WaitForExitAsync();

            if (!File.Exists(pngPath))
            {
                SetStatus("定格帧提取失败");
                return;
            }

            var freezeAsset = await MediaProbeService.ProbeAsync(pngPath);
            freezeAsset.Duration = 3.0;
            _mediaBin.Add(freezeAsset);
            _assetsById[freezeAsset.Id] = freezeAsset;
            AssetCountText.Text = _mediaBin.Count.ToString();
            UpdateMediaBinEmptyHint();
            _ = LoadAssetPreviewMetadataAsync(freezeAsset);

            var added = AddAssetToTimelineAt(freezeAsset, _playheadSeconds, 0, recordUndo: true);
            if (added != null)
            {
                TimelineCtrl.ClearSelection();
                added.IsSelected = true;
                _selectedClip = added;
                RefreshInspector(added);
                MultiPreview.SetSelectedClip(added, freezeAsset);
            }
            UpdateTotalDurationText();
            SyncScrollBarsFromTimeline();
            SyncPreviewLayers(forceSeek: true);
            SetStatus($"已生成定格帧图片（3.0s）：{freezeAsset.FileName}");
        }
        catch (Exception ex)
        {
            ModernDialog.Show(this, "定格帧失败", ex.Message, DialogIconKind.Error);
        }
    }

    private void AddMarker_Click(object sender, RoutedEventArgs e) => AddMarkerAt(_playheadSeconds);

    private void AddMarkerAt(double timeSec)
    {
        _undo.PushUndo(TimelineSnapshot.Capture(_tracks, _playheadSeconds, "添加标记点", _markers));
        UpdateUndoRedoButtons();
        var m = new TimelineMarker
        {
            TimeSeconds = Math.Max(0, timeSec),
            Label = $"标记 {_markers.Count + 1}"
        };
        _markers.Add(m);
        _markers.Sort((a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));
        TimelineCtrl.BindMarkers(_markers);
        MarkDirty();
        SetStatus($"已在 {MediaAsset.FormatTime(m.TimeSeconds)} 添加标记「{m.Label}」");
    }

    private void RenameMarker(TimelineMarker marker)
    {
        var dlg = new RenameDialog(marker.Label) { Owner = this };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.NewName))
        {
            _undo.PushUndo(TimelineSnapshot.Capture(_tracks, _playheadSeconds, "重命名标记", _markers));
            UpdateUndoRedoButtons();
            marker.Label = dlg.NewName.Trim();
            TimelineCtrl.BindMarkers(_markers);
            MarkDirty();
        }
        Activate();
    }

    private void DeleteMarker(TimelineMarker marker)
    {
        _undo.PushUndo(TimelineSnapshot.Capture(_tracks, _playheadSeconds, "删除标记", _markers));
        UpdateUndoRedoButtons();
        _markers.Remove(marker);
        TimelineCtrl.BindMarkers(_markers);
        MarkDirty();
        SetStatus($"已删除标记「{marker.Label}」");
    }

    private void JumpMarker(bool forward)
    {
        if (_markers.Count == 0) { SetStatus("时间轴上还没有标记点（按 M 添加）"); return; }
        TimelineMarker? target = forward
            ? _markers.Where(m => m.TimeSeconds > _playheadSeconds + 0.02).OrderBy(m => m.TimeSeconds).FirstOrDefault()
            : _markers.Where(m => m.TimeSeconds < _playheadSeconds - 0.02).OrderByDescending(m => m.TimeSeconds).FirstOrDefault();
        if (target == null) return;
        _playheadSeconds = target.TimeSeconds;
        TimelineCtrl.PlayheadSeconds = _playheadSeconds;
        TimecodeText.Text = MediaAsset.FormatTimePrecise(_playheadSeconds);
        SyncPreviewLayers(forceSeek: true);
        SetStatus($"已跳转到标记「{target.Label}」({MediaAsset.FormatTime(target.TimeSeconds)})");
    }
    #endregion

    private ProjectFileData BuildProjectData() => new()
    {
        Version = "1.5.0",
        Baseline = _baseline,
        MediaFilePaths = _mediaBin.Select(a => a.FilePath).ToList(),
        MediaIdByPath = _mediaBin.ToDictionary(a => a.FilePath, a => a.Id),
        Tracks = _tracks.Select(t => t.Clone()).ToList(),
        Markers = _markers.Select(m => m.Clone()).ToList(),
        PlayheadSeconds = _playheadSeconds,
        SnapEnabled = SnapToggle.IsChecked == true,
        AutoFillGapEnabled = AutoFillGapToggle.IsChecked == true
    };

    private async Task<bool> SaveProjectWithDialogAsync()
    {
        string targetPath = _currentProjectPath;
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            var dlg = new SaveFileDialog
            {
                Title = "保存雀剪工程",
                Filter = "雀剪工程 (*.qjproj)|*.qjproj",
                FileName = "未命名工程.qjproj"
            };
            bool? ok = dlg.ShowDialog(this);
            Activate();
            if (ok != true) return false;
            targetPath = dlg.FileName;
        }

        var json = JsonSerializer.Serialize(BuildProjectData(), new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(targetPath, json);
        _currentProjectPath = targetPath;
        ClearDirty();
        SetStatus($"工程已保存：{targetPath}");
        return true;
    }

    private async void SaveProject_Click(object sender, RoutedEventArgs e) => await SaveProjectWithDialogAsync();

    private async void OpenProject_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "打开雀剪工程", Filter = "雀剪工程 (*.qjproj)|*.qjproj" };
        bool? ok = dlg.ShowDialog(this);
        Activate();
        if (ok == true) await LoadProjectFromPathAsync(dlg.FileName, isRecovery: false);
    }

    private async Task LoadProjectFromPathAsync(string filePath, bool isRecovery)
    {
        try
        {
            var json = await File.ReadAllTextAsync(filePath);
            var data = JsonSerializer.Deserialize<ProjectFileData>(json);
            if (data == null) return;

            SetPlaying(false);
            MultiPreview.StopAll();
            _mediaBin.Clear();
            _assetsById.Clear();
            _tracks.Clear();
            _undo.Clear();
            _baseline = data.Baseline;
            _firstVideoBaseline = data.Baseline != null && !data.Baseline.IsCustom ? data.Baseline : null;
            TimelineCtrl.FixedCanvasDuration = _baseline?.CustomDurationSeconds;
            BaselineText.Text = _baseline?.Summary ?? "自动（首个拖入为准）";
            if (_baseline != null) MultiPreview.SetProjectCanvasResolution(_baseline.Width, _baseline.Height);

            foreach (var p in data.MediaFilePaths)
            {
                if (!File.Exists(p)) continue;
                var asset = await MediaProbeService.ProbeAsync(p);
                if (data.MediaIdByPath.TryGetValue(p, out var origId)) asset.Id = origId;
                _mediaBin.Add(asset);
                _assetsById[asset.Id] = asset;
                _ = LoadAssetPreviewMetadataAsync(asset);
            }

            _tracks.AddRange(data.Tracks);
            _markers.Clear();
            if (data.Markers != null) _markers.AddRange(data.Markers);
            TimelineCtrl.BindMarkers(_markers);
            SnapToggle.IsChecked = data.SnapEnabled;
            AutoFillGapToggle.IsChecked = data.AutoFillGapEnabled;
            TimelineCtrl.SnapEnabled = data.SnapEnabled;
            TimelineCtrl.AutoFillGapEnabled = data.AutoFillGapEnabled;
            AssetCountText.Text = _mediaBin.Count.ToString();
            UpdateMediaBinEmptyHint();

            _selectedClip = TimelineCtrl.GetPrimarySelectedClip();
            MediaAsset? sa = null;
            if (_selectedClip != null) _assetsById.TryGetValue(_selectedClip.AssetId, out sa);
            MultiPreview.SetSelectedClip(_selectedClip, sa);
            RefreshInspector(_selectedClip);

            _playheadSeconds = data.PlayheadSeconds;
            TimelineCtrl.PlayheadSeconds = data.PlayheadSeconds;
            TimecodeText.Text = MediaAsset.FormatTimePrecise(data.PlayheadSeconds);
            TimelineCtrl.FitToContent();
            UpdateTotalDurationText();
            UpdateUndoRedoButtons();
            SyncScrollBarsFromTimeline();
            SyncPreviewLayers(forceSeek: true);

            if (isRecovery)
            {
                _currentProjectPath = string.Empty;
                MarkDirty();
                SetStatus("已从自动备份恢复工程（请记得手动保存）");
            }
            else
            {
                _currentProjectPath = filePath;
                ClearDirty();
                SetStatus($"已打开工程：{filePath}");
            }
        }
        catch (Exception ex) { ModernDialog.Show(this, "打开工程失败", ex.Message, DialogIconKind.Error); }
    }
    #endregion

    #region Global Customizable Keyboard Shortcuts
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (!_hotkeys.TryMatch(Keyboard.Modifiers, key, out var action)) return;

        switch (action)
        {
            case HotkeyAction.SelectTool: SelectTool_Click(sender, e); break;
            case HotkeyAction.RazorTool: RazorTool_Click(sender, e); break;
            case HotkeyAction.PlayPause: PlayPause_Click(sender, e); break;
            case HotkeyAction.PrevFrame: PrevFrame_Click(sender, e); break;
            case HotkeyAction.NextFrame: NextFrame_Click(sender, e); break;
            case HotkeyAction.PrevKeyframe: JumpKeyframe(false); break;
            case HotkeyAction.NextKeyframe: JumpKeyframe(true); break;
            case HotkeyAction.SplitAtPlayhead: TimelineCtrl.SplitAtPlayhead(); break;
            case HotkeyAction.CopySelected:
                int copied = TimelineCtrl.CopySelectedClips();
                SetStatus(copied > 0 ? $"已复制 {copied} 个片段到剪贴板（Ctrl+V 粘贴到播放头）" : "请先选中要复制的片段");
                break;
            case HotkeyAction.PasteAtPlayhead:
                int pasted = TimelineCtrl.PasteClipsAtPlayhead();
                SetStatus(pasted > 0 ? $"已在播放头粘贴 {pasted} 个片段" : "剪贴板为空（先用 Ctrl+C 复制片段）");
                break;
            case HotkeyAction.DuplicateSelected: TimelineCtrl.DuplicateSelectedClips(); break;
            case HotkeyAction.DeleteSelected: DeleteSelected_Click(sender, e); break;
            case HotkeyAction.AddMarker: AddMarkerAt(_playheadSeconds); break;
            case HotkeyAction.PrevMarker: JumpMarker(false); break;
            case HotkeyAction.NextMarker: JumpMarker(true); break;
            case HotkeyAction.FreezeFrame: _ = FreezeCurrentFrameAsync(); break;
            case HotkeyAction.Undo: Undo_Click(sender, e); break;
            case HotkeyAction.Redo: Redo_Click(sender, e); break;
            case HotkeyAction.ToggleSnap: SnapToggle.IsChecked = !(SnapToggle.IsChecked == true); TimelineOption_Click(sender, e); break;
            case HotkeyAction.ToggleAutoFill: AutoFillGapToggle.IsChecked = !(AutoFillGapToggle.IsChecked == true); TimelineOption_Click(sender, e); break;
            case HotkeyAction.ImportMedia: ImportMedia_Click(sender, e); break;
            case HotkeyAction.SaveProject: SaveProject_Click(sender, e); break;
            case HotkeyAction.OpenExport: OpenExport_Click(sender, e); break;
            case HotkeyAction.Snapshot: Snapshot_Click(sender, e); break;
            case HotkeyAction.FitZoom: TimelineCtrl.FitToContent(); break;
            case HotkeyAction.PlayReverse:
                _playbackSpeed = _isPlaying && _playbackBackward ? Math.Min(4.0, _playbackSpeed * 2.0) : 1.0;
                _playbackBackward = true; MultiPreview.SetPlayDirectionAll(true);
                SpeedBadgeBtn.Content = $"-{_playbackSpeed:0.##}x ▾"; SetPlaying(true); break;
            case HotkeyAction.PlayStop: SetPlaying(false); ApplyPlaybackSpeed(1.0); break;
            case HotkeyAction.PlayForward:
                _playbackSpeed = _isPlaying && !_playbackBackward ? Math.Min(8.0, _playbackSpeed * 2.0) : 1.0;
                _playbackBackward = false; MultiPreview.SetPlayDirectionAll(false);
                SpeedBadgeBtn.Content = $"{_playbackSpeed:0.##}x ▾"; SetPlaying(true); break;
        }
        e.Handled = true;
    }
    #endregion

    private void SetStatus(string text) => StatusText.Text = text;

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_isProjectDirty && (_tracks.Count > 0 || _mediaBin.Count > 0))
        {
            var choice = ModernDialog.ShowThreeWay(
                this,
                "工程尚未保存",
                "当前剪辑工程有尚未保存的修改。\n\n关闭软件前是否先保存工程文件？",
                primaryText: "保存并退出",
                secondaryText: "不保存退出",
                cancelText: "取消",
                icon: DialogIconKind.Warning);

            if (choice == DialogChoice.Cancel)
            {
                e.Cancel = true;
                return;
            }
            if (choice == DialogChoice.Primary)
            {
                // Run synchronous save dialog cleanly before allowing exit
                string target = _currentProjectPath;
                if (string.IsNullOrWhiteSpace(target))
                {
                    var dlg = new SaveFileDialog { Title = "保存雀剪工程", Filter = "雀剪工程 (*.qjproj)|*.qjproj", FileName = "未命名工程.qjproj" };
                    if (dlg.ShowDialog(this) != true) { e.Cancel = true; return; }
                    target = dlg.FileName;
                }
                var json = JsonSerializer.Serialize(BuildProjectData(), new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(target, json);
                _currentProjectPath = target;
                ClearDirty();
            }
        }

        _settings.LastShutdownClean = true;
        AppSettingsService.Save(_settings);

        _autoSaveTimer.Stop();
        ThemeManager.ThemeChanged -= OnThemeChanged;
        CompositionTarget.Rendering -= OnRenderTick;
        MultiPreview.Cleanup();
    }
}
