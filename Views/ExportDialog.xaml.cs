using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using QueJian.Models;
using QueJian.Services;

namespace QueJian.Views;

public partial class ExportDialog : Window
{
    private readonly IReadOnlyList<TimelineTrack> _tracks;
    private readonly IReadOnlyDictionary<string, MediaAsset> _assetsById;
    private readonly ProjectBaseline? _baseline;
    private readonly ExportService _exportService;
    private readonly AppSettings _settings;
    private readonly Action? _onExportFinished;

    private bool _isUpdatingUi;
    private bool _isExporting;
    private CancellationTokenSource? _exportCts;
    private string _lastExportOutputPath = string.Empty;

    public ExportDialog(
        IReadOnlyList<TimelineTrack> tracks,
        IReadOnlyDictionary<string, MediaAsset> assetsById,
        ProjectBaseline? baseline,
        ExportService exportService,
        AppSettings settings,
        string suggestedFileName,
        Action? onExportFinished = null)
    {
        _tracks = tracks;
        _assetsById = assetsById;
        _baseline = baseline;
        _exportService = exportService;
        _settings = settings;
        _onExportFinished = onExportFinished;

        _isUpdatingUi = true;
        InitializeComponent();
        LoadFromSettings(suggestedFileName);
        _isUpdatingUi = false;

        Loaded += (_, _) =>
        {
            ThemeManager.ApplyWindowTitleBarTheme(this, ThemeManager.IsDarkMode);
            UpdateRateControlVisibility();
            UpdateAudioBitrateVisibility();
            UpdateExportExtBadge();
            UpdateLosslessWarning();
            UpdateExportEstimate();
        };
        Closing += (_, e) =>
        {
            if (_isExporting)
            {
                if (!ModernDialog.Confirm(this, "导出进行中", "当前正在导出视频，关闭窗口将取消导出。\n\n是否确认取消并关闭？", "取消导出并关闭", "继续等待", DialogIconKind.Warning))
                {
                    e.Cancel = true;
                    return;
                }
                _exportCts?.Cancel();
            }
            SaveCurrentOptionsToSettings();
            Owner?.Activate();
        };
    }

    private void LoadFromSettings(string suggestedFileName)
    {
        var opt = _settings.LastExportOptions ?? new ExportOptions();

        bool lossless = opt.Mode == ExportMode.Lossless;
        LosslessModeBtn.IsChecked = lossless;
        EncodeModeBtn.IsChecked = !lossless;
        LosslessOptionsPanel.Visibility = lossless ? Visibility.Visible : Visibility.Collapsed;
        EncodeOptionsPanel.Visibility = lossless ? Visibility.Collapsed : Visibility.Visible;

        // Default Encode mode to CompositePiP so all visual effects are preserved cleanly
        bool composite = opt.MultiVideoMode == MultiVideoExportMode.CompositePiP;
        MultiVideoCompositeBtn.IsChecked = composite;
        MultiVideoSeparateBtn.IsChecked = !composite;
        UpdateMultiVideoPanelVisibility();

        SmartCutCheck.IsChecked = opt.UseSmartCut;
        BatchSeparateCheck.IsChecked = opt.BatchSeparateSegments;

        bool gpu = opt.EncoderBackend == EncoderBackend.GpuNvenc;
        GpuEncodeBtn.IsChecked = gpu;
        CpuEncodeBtn.IsChecked = !gpu;

        SelectComboByTag(VideoCodecCombo, opt.VideoCodec);
        SelectComboByTag(PresetCombo, opt.Preset);
        SelectComboByTag(AudioCodecCombo, opt.AudioCodec);
        SelectComboByTag(AudioBitrateCombo, opt.AudioBitrateKbps.ToString());
        SelectComboByTag(TrackFilterCombo, opt.TrackFilter.ToString());
        SelectComboByTag(ContainerCombo, opt.ContainerFormat);

        RateVbrRadio.IsChecked = opt.RateControl == RateControlMode.Vbr;
        RateCbrRadio.IsChecked = opt.RateControl == RateControlMode.Cbr;
        RateCrfRadio.IsChecked = opt.RateControl == RateControlMode.Crf;

        TargetBitrateSlider.Value = Math.Clamp(opt.TargetBitrateMbps, TargetBitrateSlider.Minimum, TargetBitrateSlider.Maximum);
        TargetBitrateBox.Text = opt.TargetBitrateMbps.ToString("0.#", CultureInfo.InvariantCulture);
        MaxBitrateSlider.Value = Math.Clamp(Math.Max(opt.TargetBitrateMbps, opt.MaxBitrateMbps), MaxBitrateSlider.Minimum, MaxBitrateSlider.Maximum);
        MaxBitrateBox.Text = Math.Max(opt.TargetBitrateMbps, opt.MaxBitrateMbps).ToString("0.#", CultureInfo.InvariantCulture);
        CrfSlider.Value = Math.Clamp(opt.CrfValue, CrfSlider.Minimum, CrfSlider.Maximum);
        CrfBox.Text = opt.CrfValue.ToString();

        ExportFileNameBox.Text = string.IsNullOrWhiteSpace(suggestedFileName) ? "雀剪导出" : suggestedFileName;
        ExportFolderBox.Text = !string.IsNullOrWhiteSpace(_settings.DefaultExportFolder)
            ? _settings.DefaultExportFolder
            : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
    }

    private static void SelectComboByTag(ComboBox combo, string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return;
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void UpdateMultiVideoPanelVisibility()
    {
        if (MultiVideoModePanel == null || LosslessMultiTrackBadge == null) return;
        int activeVideoCount = ExportService.GetActiveTracksByKind(_tracks, TrackKind.Video)
            .Count(t => t.Clips.Any(c => c.Duration > 0.01));
        bool lossless = LosslessModeBtn?.IsChecked == true;

        if (activeVideoCount <= 1)
        {
            MultiVideoModePanel.Visibility = Visibility.Collapsed;
            LosslessMultiTrackBadge.Visibility = Visibility.Collapsed;
            return;
        }

        if (lossless)
        {
            MultiVideoModePanel.Visibility = Visibility.Collapsed;
            LosslessMultiTrackBadge.Visibility = Visibility.Visible;
            LosslessMultiTrackText.Text = $"检测到 {activeVideoCount} 条视频轨：无损直出将自动采用「独立多轨封装」（播放器可切轨、重导仍多轨）。如需叠成一条画中画，请切到「压制编码」。";
        }
        else
        {
            LosslessMultiTrackBadge.Visibility = Visibility.Collapsed;
            MultiVideoModePanel.Visibility = Visibility.Visible;
            MultiVideoModeTitle.Text = $"多视频轨导出方式（当前 {activeVideoCount} 条视频轨）";
        }
    }

    private void ExportMode_Click(object sender, RoutedEventArgs e)
    {
        bool lossless = ReferenceEquals(sender, LosslessModeBtn);
        LosslessModeBtn.IsChecked = lossless;
        EncodeModeBtn.IsChecked = !lossless;
        LosslessOptionsPanel.Visibility = lossless ? Visibility.Visible : Visibility.Collapsed;
        EncodeOptionsPanel.Visibility = lossless ? Visibility.Collapsed : Visibility.Visible;
        if (!lossless)
        {
            MultiVideoCompositeBtn.IsChecked = true;
            MultiVideoSeparateBtn.IsChecked = false;
        }
        UpdateMultiVideoPanelVisibility();
        UpdateLosslessWarning();
        UpdateExportEstimate();
    }

    private void MultiVideoMode_Click(object sender, RoutedEventArgs e)
    {
        bool separate = ReferenceEquals(sender, MultiVideoSeparateBtn);
        MultiVideoSeparateBtn.IsChecked = separate;
        MultiVideoCompositeBtn.IsChecked = !separate;
        UpdateLosslessWarning();
        UpdateExportEstimate();
    }

    private void SwitchToEncode_Click(object sender, RoutedEventArgs e)
    {
        LosslessModeBtn.IsChecked = false;
        EncodeModeBtn.IsChecked = true;
        LosslessOptionsPanel.Visibility = Visibility.Collapsed;
        EncodeOptionsPanel.Visibility = Visibility.Visible;
        MultiVideoCompositeBtn.IsChecked = true;
        MultiVideoSeparateBtn.IsChecked = false;
        UpdateMultiVideoPanelVisibility();
        UpdateLosslessWarning();
        UpdateExportEstimate();
    }

    private void UpdateLosslessWarning()
    {
        if (LosslessWarningBanner == null || LosslessTransformInfoBanner == null) return;
        bool lossless = LosslessModeBtn?.IsChecked == true;
        if (!lossless)
        {
            LosslessWarningBanner.Visibility = Visibility.Collapsed;
            LosslessTransformInfoBanner.Visibility = Visibility.Collapsed;
            return;
        }

        // Lossless mode ALWAYS uses SeparateTracks (no PiP conflict warning!)
        bool hasEncodeOnly = ExportService.HasEncodeOnlyEdits(_tracks, _assetsById, out var reason, MultiVideoExportMode.SeparateTracks);
        bool hasLosslessTransform = ExportService.HasLosslessSupportedTransforms(_tracks, _assetsById, out var losslessReason);

        if (hasLosslessTransform)
        {
            LosslessTransformInfoText.Text = $"已检测到「{losslessReason}」，无损直出将直接写入旋转标签 / H.264-HEVC 比特流裁切（零重编码、零画质损失）。";
            LosslessTransformInfoBanner.Visibility = Visibility.Visible;
        }
        else
        {
            LosslessTransformInfoBanner.Visibility = Visibility.Collapsed;
        }

        if (hasEncodeOnly)
        {
            LosslessWarningText.Text = $"检测到时间轴包含「{reason}」；无损直出无法应用此类像素重算效果。如需完整保留全部效果，请切换到压制编码模式。";
            LosslessWarningBanner.Visibility = Visibility.Visible;
        }
        else
        {
            LosslessWarningBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void EncodeBackend_Click(object sender, RoutedEventArgs e)
    {
        bool gpu = ReferenceEquals(sender, GpuEncodeBtn);
        GpuEncodeBtn.IsChecked = gpu;
        CpuEncodeBtn.IsChecked = !gpu;
        UpdateExportEstimate();
    }

    private void RateMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi) return;
        UpdateRateControlVisibility();
        UpdateExportEstimate();
    }

    private void UpdateRateControlVisibility()
    {
        if (TargetBitrateRow == null || MaxBitrateRow == null || CrfRow == null) return;
        bool isVbr = RateVbrRadio?.IsChecked == true;
        bool isCbr = RateCbrRadio?.IsChecked == true;
        bool isCrf = RateCrfRadio?.IsChecked == true;

        TargetBitrateRow.Visibility = (isVbr || isCbr) ? Visibility.Visible : Visibility.Collapsed;
        MaxBitrateRow.Visibility = isVbr ? Visibility.Visible : Visibility.Collapsed;
        CrfRow.Visibility = isCrf ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TargetBitrateSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingUi || TargetBitrateBox == null) return;
        _isUpdatingUi = true;
        double val = Math.Round(TargetBitrateSlider.Value, 1);
        TargetBitrateBox.Text = val.ToString("0.#", CultureInfo.InvariantCulture);
        if (MaxBitrateSlider != null && MaxBitrateSlider.Value < val)
        {
            MaxBitrateSlider.Value = val;
            MaxBitrateBox.Text = val.ToString("0.#", CultureInfo.InvariantCulture);
        }
        _isUpdatingUi = false;
        UpdateExportEstimate();
    }

    private void TargetBitrateBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingUi || TargetBitrateSlider == null) return;
        if (double.TryParse(TargetBitrateBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
        {
            _isUpdatingUi = true;
            val = Math.Clamp(val, 0.2, 200);
            TargetBitrateSlider.Value = Math.Clamp(val, TargetBitrateSlider.Minimum, TargetBitrateSlider.Maximum);
            _isUpdatingUi = false;
            UpdateExportEstimate();
        }
    }

    private void MaxBitrateSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingUi || MaxBitrateBox == null) return;
        _isUpdatingUi = true;
        double val = Math.Max(TargetBitrateSlider?.Value ?? 0.5, Math.Round(MaxBitrateSlider.Value, 1));
        MaxBitrateSlider.Value = val;
        MaxBitrateBox.Text = val.ToString("0.#", CultureInfo.InvariantCulture);
        _isUpdatingUi = false;
        UpdateExportEstimate();
    }

    private void MaxBitrateBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingUi || MaxBitrateSlider == null) return;
        if (double.TryParse(MaxBitrateBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
        {
            _isUpdatingUi = true;
            MaxBitrateSlider.Value = Math.Clamp(val, MaxBitrateSlider.Minimum, MaxBitrateSlider.Maximum);
            _isUpdatingUi = false;
            UpdateExportEstimate();
        }
    }

    private void CrfSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingUi || CrfBox == null) return;
        _isUpdatingUi = true;
        CrfBox.Text = ((int)Math.Round(CrfSlider.Value)).ToString();
        _isUpdatingUi = false;
        UpdateExportEstimate();
    }

    private void CrfBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingUi || CrfSlider == null) return;
        if (int.TryParse(CrfBox.Text, out var val))
        {
            _isUpdatingUi = true;
            CrfSlider.Value = Math.Clamp(val, CrfSlider.Minimum, CrfSlider.Maximum);
            _isUpdatingUi = false;
            UpdateExportEstimate();
        }
    }

    private void AudioCodecCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi) return;
        UpdateAudioBitrateVisibility();
        UpdateExportEstimate();
    }

    private void UpdateAudioBitrateVisibility()
    {
        if (AudioCodecCombo == null || AudioBitrateCombo == null || AudioLosslessBadge == null) return;
        var codecTag = (AudioCodecCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "aac";
        bool isLossless = codecTag is "copy" or "flac";
        AudioBitrateCombo.Visibility = isLossless ? Visibility.Collapsed : Visibility.Visible;
        AudioLosslessBadge.Visibility = isLossless ? Visibility.Visible : Visibility.Collapsed;
        AudioBitrateLabel.Text = isLossless ? "音频码率" : "音频码率 (kbps)";
    }

    private void ResolutionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi || CustomResPanel == null) return;
        var tag = (ResolutionCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        CustomResPanel.Visibility = tag == "custom" ? Visibility.Visible : Visibility.Collapsed;
        UpdateExportEstimate();
    }

    private void FpsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi || CustomFpsPanel == null) return;
        var tag = (FpsCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        CustomFpsPanel.Visibility = tag == "custom" ? Visibility.Visible : Visibility.Collapsed;
        UpdateExportEstimate();
    }

    private void ContainerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi) return;
        UpdateExportExtBadge();
        UpdateExportEstimate();
    }

    private void UpdateExportExtBadge()
    {
        if (ExportExtBadge == null || ContainerCombo == null) return;
        var ext = (ContainerCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "mkv";
        ExportExtBadge.Text = $".{ext}";
    }

    private void ExportOptionChanged(object sender, RoutedEventArgs e)
    {
        if (!_isUpdatingUi) UpdateExportEstimate();
    }

    private void ExportOptionSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isUpdatingUi) UpdateExportEstimate();
    }

    private void ExportTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isUpdatingUi) UpdateExportEstimate();
    }

    private void BrowseExportFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择视频导出文件夹",
            InitialDirectory = Directory.Exists(ExportFolderBox.Text)
                ? ExportFolderBox.Text
                : Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
        };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            ExportFolderBox.Text = dlg.FolderName;
            _settings.DefaultExportFolder = dlg.FolderName;
            AppSettingsService.Save(_settings);
        }
    }

    private ExportOptions BuildExportOptions()
    {
        var filterTag = (TrackFilterCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "All";
        var filter = filterTag switch
        {
            "VideoOnly" => TrackExportFilter.VideoOnly,
            "AudioOnly" => TrackExportFilter.AudioOnly,
            _ => TrackExportFilter.All
        };

        var rateMode = RateCbrRadio?.IsChecked == true
            ? RateControlMode.Cbr
            : (RateCrfRadio?.IsChecked == true ? RateControlMode.Crf : RateControlMode.Vbr);

        double targetMbps = double.TryParse(TargetBitrateBox?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var tm) ? Math.Clamp(tm, 0.2, 200) : 15.0;
        double maxMbps = double.TryParse(MaxBitrateBox?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var mm) ? Math.Clamp(mm, targetMbps, 250) : Math.Max(targetMbps, 22.0);

        bool lossless = LosslessModeBtn?.IsChecked == true;
        var opt = new ExportOptions
        {
            Mode = lossless ? ExportMode.Lossless : ExportMode.Encode,
            MultiVideoMode = lossless
                ? MultiVideoExportMode.SeparateTracks
                : (MultiVideoSeparateBtn?.IsChecked == true ? MultiVideoExportMode.SeparateTracks : MultiVideoExportMode.CompositePiP),
            UseSmartCut = SmartCutCheck?.IsChecked == true,
            BatchSeparateSegments = BatchSeparateCheck?.IsChecked == true,
            TrackFilter = filter,
            ContainerFormat = (ContainerCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "mkv",
            EncoderBackend = GpuEncodeBtn?.IsChecked == true ? EncoderBackend.GpuNvenc : EncoderBackend.CpuSoftware,
            VideoCodec = (VideoCodecCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "h264",
            Preset = (PresetCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "fast",
            RateControl = rateMode,
            TargetBitrateMbps = targetMbps,
            MaxBitrateMbps = maxMbps,
            CrfValue = int.TryParse(CrfBox?.Text, out var crf) ? Math.Clamp(crf, 10, 45) : 21,
            AudioCodec = (AudioCodecCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "aac",
            AudioBitrateKbps = int.TryParse((AudioBitrateCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var ab) ? ab : 192
        };

        var resTag = (ResolutionCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "orig";
        if (resTag == "custom")
        {
            if (int.TryParse(CustomWidthBox?.Text, out var cw) && int.TryParse(CustomHeightBox?.Text, out var ch) && cw >= 64 && ch >= 64)
            {
                opt.TargetWidth = cw;
                opt.TargetHeight = ch;
            }
        }
        else if (resTag.Contains('x'))
        {
            var parts = resTag.Split('x');
            opt.TargetWidth = int.Parse(parts[0]);
            opt.TargetHeight = int.Parse(parts[1]);
        }

        var fpsTag = (FpsCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "orig";
        if (fpsTag == "custom")
        {
            if (double.TryParse(CustomFpsBox?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var cf) && cf > 1 && cf <= 240)
                opt.TargetFps = cf;
        }
        else if (double.TryParse(fpsTag, out var pf))
        {
            opt.TargetFps = pf;
        }

        return opt;
    }

    private void SaveCurrentOptionsToSettings()
    {
        try
        {
            _settings.LastExportOptions = BuildExportOptions();
            if (!string.IsNullOrWhiteSpace(ExportFolderBox.Text))
                _settings.DefaultExportFolder = ExportFolderBox.Text.Trim();
            AppSettingsService.Save(_settings);
        }
        catch { }
    }

    private void UpdateExportEstimate()
    {
        if (EstimatedSizeText == null || EstimatedDetailText == null) return;
        var opt = BuildExportOptions();
        var est = _exportService.EstimateExportSize(_tracks, _assetsById, opt);
        EstimatedSizeText.Text = est.SummaryText;
        EstimatedDetailText.Text = est.DetailText;
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting) return;
        var opt = BuildExportOptions();
        var ext = opt.TrackFilter == TrackExportFilter.AudioOnly && opt.ContainerFormat is "mkv" or "mp4" or "mov"
            ? "m4a"
            : opt.ContainerFormat;
        opt.ContainerFormat = ext;

        var outDir = ExportFolderBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(outDir))
        {
            ModernDialog.Show(this, "导出设置提示", "请先选择有效的导出文件夹位置。", DialogIconKind.Warning);
            return;
        }

        var rawName = ExportFileNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(rawName))
            rawName = "雀剪导出";

        foreach (var ch in Path.GetInvalidFileNameChars())
            rawName = rawName.Replace(ch, '_');

        var fullOutputPath = Path.Combine(outDir, $"{rawName}.{ext}");

        if (!opt.BatchSeparateSegments && File.Exists(fullOutputPath))
        {
            if (!ModernDialog.Confirm(this, "覆盖确认",
                    $"目标位置已存在同名文件：\n{fullOutputPath}\n\n是否覆盖？",
                    confirmText: "覆盖导出", cancelText: "取消", icon: DialogIconKind.Warning))
                return;
        }

        try { Directory.CreateDirectory(outDir); }
        catch (Exception ex)
        {
            ModernDialog.Show(this, "无法创建目录", ex.Message, DialogIconKind.Error);
            return;
        }

        SaveCurrentOptionsToSettings();

        _isExporting = true;
        _exportCts = new CancellationTokenSource();
        ExportBtn.IsEnabled = false;
        CancelExportBtn.Visibility = Visibility.Visible;
        ExportProgressBar.Visibility = Visibility.Visible;
        ExportStatusText.Visibility = Visibility.Visible;
        ExportResultCard.Visibility = Visibility.Collapsed;
        ExportProgressBar.Value = 0;

        var sw = Stopwatch.StartNew();
        try
        {
            var progress = new Progress<ExportProgressReport>(r =>
            {
                ExportProgressBar.Value = Math.Clamp(r.Fraction, 0, 1);
                ExportStatusText.Text = string.Join(" · ", new[] { r.Stage, r.SpeedText, r.SizeText }.Where(s => !string.IsNullOrWhiteSpace(s)));
            });

            var outputs = await _exportService.ExportAsync(_tracks, _assetsById, opt, fullOutputPath, progress, _exportCts.Token, _baseline);
            sw.Stop();

            long totalBytes = outputs.Where(File.Exists).Sum(f => new FileInfo(f).Length);
            _lastExportOutputPath = outputs.FirstOrDefault() ?? fullOutputPath;

            ExportProgressBar.Value = 1;
            ExportStatusText.Text = $"完成！耗时 {sw.Elapsed.TotalSeconds:0.1}s";
            ExportResultCard.Visibility = Visibility.Visible;
            ExportResultTitle.Text = outputs.Count > 1 ? $"✓ 批量导出成功（共 {outputs.Count} 个文件）" : "✓ 导出成功";
            ExportResultInfo.Text = $"实际体积：{MediaAsset.FormatBytes(totalBytes)} · 耗时 {sw.Elapsed.TotalSeconds:0.2} 秒\n{_lastExportOutputPath}";
            _onExportFinished?.Invoke();
        }
        catch (OperationCanceledException)
        {
            ExportStatusText.Text = "已取消导出";
        }
        catch (Exception ex)
        {
            ExportStatusText.Text = "导出失败";
            ModernDialog.Show(this, "导出失败", ex.Message, DialogIconKind.Error);
        }
        finally
        {
            _isExporting = false;
            _exportCts?.Dispose();
            _exportCts = null;
            ExportBtn.IsEnabled = true;
            CancelExportBtn.Visibility = Visibility.Collapsed;
            _onExportFinished?.Invoke();
        }
    }

    private void CancelExport_Click(object sender, RoutedEventArgs e) => _exportCts?.Cancel();

    private void OpenLastExportFolder_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastExportOutputPath)) return;
        if (File.Exists(_lastExportOutputPath))
            Process.Start("explorer.exe", $"/select,\"{_lastExportOutputPath}\"");
        else if (Directory.Exists(Path.GetDirectoryName(_lastExportOutputPath)))
            Process.Start("explorer.exe", Path.GetDirectoryName(_lastExportOutputPath)!);
    }
}
