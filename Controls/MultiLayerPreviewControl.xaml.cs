using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QueJian.Models;
using QueJian.Services;

namespace QueJian.Controls;

public readonly record struct ActivePreviewLayer(
    TimelineTrack Track,
    TimelineClip Clip,
    MediaAsset Asset,
    double EffectiveOpacityPercent);

public readonly record struct ActiveAudioLayer(
    TimelineTrack Track,
    TimelineClip Clip,
    MediaAsset Asset,
    double EffectiveGainDb,
    double FadeFactor01);

/// <summary>
/// True multi-track GPU-composited WPF preview canvas (zero HwndHost airspace issues).
/// Uses non-blocking double-buffered MpvLayerPlayer threads + independent multi-track
/// MpvAudioPlayer WASAPI mixing, Stretch.Uniform aspect-lock, jitter-free resolution budget,
/// exact cropped-center bounding box, 4 corner scale handles, AND 4 direct edge crop handles!
/// </summary>
public partial class MultiLayerPreviewControl : UserControl
{
    private const int MaxSimultaneousVideoPlayers = 4;
    private const int MaxSimultaneousAudioPlayers = 6;

    private sealed class LayerVisualCache
    {
        public ScaleTransform Scale { get; } = new(1, 1);
        public RotateTransform Rotate { get; } = new(0);
        public TranslateTransform Translate { get; } = new(0, 0);
        public TransformGroup Group { get; } = new();
        public RectangleGeometry ClipGeo { get; } = new();

        public LayerVisualCache()
        {
            Group.Children.Add(Scale);
            Group.Children.Add(Rotate);
            Group.Children.Add(Translate);
        }
    }

    private readonly Dictionary<string, MpvLayerPlayer> _playersByTrackId = new();
    private readonly Dictionary<string, MpvAudioPlayer> _audioPlayersByTrackId = new();
    private readonly Dictionary<string, Image> _layerImagesByTrackId = new();
    private readonly Dictionary<string, LayerVisualCache> _layerVisualCache = new();
    private readonly Dictionary<string, (TimelineClip Clip, MediaAsset Asset, double OpacityPct)> _lastLayerStates = new();
    private readonly Dictionary<string, BitmapSource> _rawImageCache = new();
    private readonly Dictionary<(string assetId, ClipBlendMode mode), BitmapSource> _blendedImageCache = new();
    private readonly RotateTransform _selectionBoxRotate = new(0);
    private readonly RotateTransform _cropHandleRotate = new(0);

    private double _canvasBaseW = 1920;
    private double _canvasBaseH = 1080;
    private double _previewZoomPercent; // 0 = Fit
    private int _previewQualityDivisor = 1; // 1 = 原画, 2 = 1/2, 4 = 1/4
    private bool _showMediaBorder = true;
    private bool _showCompositionGuides;
    private bool _useGpuDecode = true;
    private string _primaryVideoTrackId = string.Empty;
    private string _primaryAudioTrackId = string.Empty;

    private TimelineClip? _selectedClip;
    private MediaAsset? _selectedAsset;
    private bool _isDraggingMove;
    private bool _isDraggingHandle;
    private bool _isDraggingCrop;
    private bool _edgeDragIsCrop;
    private bool _isDraggingRotate;
    private bool _isPanningCanvas;
    private Point _panStartPt;
    private double _panOriginX;
    private double _panOriginY;
    private double _dragStartAngleDeg;
    private double _dragOriginRotation;
    private string _activeCropEdge = string.Empty;
    private Point _dragStartPt;
    private double _dragOriginPosX;
    private double _dragOriginPosY;
    private double _dragOriginScaleX;
    private double _dragOriginScaleY;
    private double _dragOriginCropT, _dragOriginCropB, _dragOriginCropL, _dragOriginCropR;
    private bool _showCenterXGuide;
    private bool _showCenterYGuide;

    public int PreviewQualityDivisor
    {
        get => _previewQualityDivisor;
        set
        {
            int next = value is 1 or 2 or 4 ? value : 1;
            if (_previewQualityDivisor == next) return;
            _previewQualityDivisor = next;
            foreach (var p in _playersByTrackId.Values)
                p.ForceRedrawNextTick();
        }
    }

    public bool ShowMediaBorder
    {
        get => _showMediaBorder;
        set
        {
            _showMediaBorder = value;
            UpdateSelectionOverlay();
        }
    }

    public bool ShowCompositionGuides
    {
        get => _showCompositionGuides;
        set
        {
            _showCompositionGuides = value;
            CompositionGuideOverlay.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            if (value) UpdateCompositionGuides();
        }
    }

    public double PreviewZoomPercent
    {
        get => _previewZoomPercent;
        set
        {
            _previewZoomPercent = value <= 0 ? 0 : Math.Clamp(value, 15, 300);
            if (_previewZoomPercent <= 0) ResetCanvasPan();
            UpdateCanvasLayout();
            UpdateSelectionOverlay();
        }
    }

    public void ResetCanvasPan()
    {
        CanvasPanTransform.X = 0;
        CanvasPanTransform.Y = 0;
    }

    public void ApplyGridStyle(bool isDashed, string colorHex, double opacity, double thickness)
    {
        opacity = Math.Clamp(opacity, 0.1, 1.0);
        thickness = Math.Clamp(thickness, 1.0, 3.0);
        Color baseColor = Color.FromRgb(0x00, 0xB4, 0xD8);
        try
        {
            if (!string.IsNullOrWhiteSpace(colorHex) && ColorConverter.ConvertFromString(colorHex.Trim()) is Color parsed)
                baseColor = parsed;
        }
        catch { }

        var brush = new SolidColorBrush(Color.FromArgb(
            (byte)Math.Round(opacity * 255.0),
            baseColor.R, baseColor.G, baseColor.B));
        brush.Freeze();

        var dashMain = isDashed ? new DoubleCollection { 4, 3 } : null;
        var dashSafe = isDashed ? new DoubleCollection { 6, 4 } : null;

        foreach (var line in new[] { GuideV1, GuideV2, GuideH1, GuideH2 })
        {
            line.Stroke = brush;
            line.StrokeThickness = thickness;
            line.StrokeDashArray = dashMain?.Clone() ?? new DoubleCollection();
        }
        GuideSafeRect.Stroke = brush;
        GuideSafeRect.StrokeThickness = thickness;
        GuideSafeRect.StrokeDashArray = dashSafe?.Clone() ?? new DoubleCollection();

        // Keep center cross solid for crisp center targeting
        GuideCrossH.Stroke = brush;
        GuideCrossH.StrokeThickness = thickness;
        GuideCrossH.StrokeDashArray = new DoubleCollection();
        GuideCrossV.Stroke = brush;
        GuideCrossV.StrokeThickness = thickness;
        GuideCrossV.StrokeDashArray = new DoubleCollection();
    }

    private void Pasteboard_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        _isPanningCanvas = true;
        _panStartPt = e.GetPosition(Pasteboard);
        _panOriginX = CanvasPanTransform.X;
        _panOriginY = CanvasPanTransform.Y;
        Pasteboard.Cursor = Cursors.SizeAll;
        Pasteboard.CaptureMouse();
        e.Handled = true;
    }

    private void Pasteboard_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanningCanvas) return;
        var pt = e.GetPosition(Pasteboard);
        double maxPanX = Math.Max(CanvasFrame.Width, Pasteboard.ActualWidth);
        double maxPanY = Math.Max(CanvasFrame.Height, Pasteboard.ActualHeight);
        CanvasPanTransform.X = Math.Clamp(_panOriginX + (pt.X - _panStartPt.X), -maxPanX, maxPanX);
        CanvasPanTransform.Y = Math.Clamp(_panOriginY + (pt.Y - _panStartPt.Y), -maxPanY, maxPanY);
        e.Handled = true;
    }

    private void Pasteboard_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPanningCanvas || e.ChangedButton != MouseButton.Middle) return;
        _isPanningCanvas = false;
        Pasteboard.Cursor = Cursors.Arrow;
        Pasteboard.ReleaseMouseCapture();
        e.Handled = true;
    }

    public event Action? TransformEditStarted;
    public event Action<TimelineClip>? ClipTransformChanged;
    public event Action<int, bool>? PreviewWheelZoomRequested; // delta, isShift
    public event Action<string>? PreviewContextActionRequested;

    public MultiLayerPreviewControl()
    {
        InitializeComponent();
        SelectionBox.RenderTransform = _selectionBoxRotate;
        HandleCropT.RenderTransform = _cropHandleRotate;
        HandleCropB.RenderTransform = _cropHandleRotate;
        HandleCropL.RenderTransform = _cropHandleRotate;
        HandleCropR.RenderTransform = _cropHandleRotate;
    }

    /// <summary>
    /// Stable single-source-of-truth render budget (does NOT toggle size between play/pause -> zero jitter!).
    /// </summary>
    private (int maxW, int maxH) ComputeRenderBudget(int activeVideoCount)
    {
        var src = PresentationSource.FromVisual(this);
        double dpiX = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double dpiY = src?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
        double cw = Math.Max(320, CanvasFrame.Width * dpiX);
        double ch = Math.Max(180, CanvasFrame.Height * dpiY);

        double div = _previewQualityDivisor is 1 or 2 or 4 ? _previewQualityDivisor : 1.0;
        int w = (int)Math.Round(cw / div);
        int h = (int)Math.Round(ch / div);

        int capW = activeVideoCount > 1 && _previewQualityDivisor == 1 ? 1280 : 1920;
        int capH = activeVideoCount > 1 && _previewQualityDivisor == 1 ? 720 : 1080;

        w = Math.Clamp(w, 320, capW);
        h = Math.Clamp(h, 180, capH);
        return ((w / 4) * 4, (h / 4) * 4);
    }

    public void SetProjectCanvasResolution(double width, double height)
    {
        _canvasBaseW = Math.Max(64, width);
        _canvasBaseH = Math.Max(64, height);
        UpdateCanvasLayout();
        UpdateSelectionOverlay();
    }

    private void Pasteboard_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateCanvasLayout();
        UpdateSelectionOverlay();
    }

    private void UpdateCanvasLayout()
    {
        double availW = Pasteboard.ActualWidth;
        double availH = Pasteboard.ActualHeight;
        if (availW <= 20 || availH <= 20) return;

        double aspect = _canvasBaseW / Math.Max(1.0, _canvasBaseH);
        double pad = 20;
        double fitW = Math.Max(80, availW - pad);
        double fitH = Math.Max(60, availH - pad);
        if (fitW / fitH > aspect) fitW = fitH * aspect;
        else fitH = fitW / aspect;

        double targetW, targetH;
        if (_previewZoomPercent <= 0)
        {
            targetW = fitW;
            targetH = fitH;
        }
        else
        {
            targetW = Math.Clamp(fitW * (_previewZoomPercent / 100.0), 60, Math.Max(fitW, availW * 2.5));
            targetH = targetW / aspect;
        }

        CanvasFrame.Width = Math.Round(targetW);
        CanvasFrame.Height = Math.Round(targetH);
        if (_showCompositionGuides) UpdateCompositionGuides();
        foreach (var kv in _lastLayerStates)
        {
            if (_layerImagesByTrackId.TryGetValue(kv.Key, out var img))
                ApplyLayerVisualTransform(kv.Key, img, kv.Value.Clip, kv.Value.Asset, CanvasFrame.Width, CanvasFrame.Height, kv.Value.OpacityPct);
        }
    }

    private void UpdateCompositionGuides()
    {
        double cw = CanvasFrame.Width;
        double ch = CanvasFrame.Height;
        if (cw <= 20 || ch <= 20) return;

        GuideV1.X1 = GuideV1.X2 = cw / 3.0; GuideV1.Y1 = 0; GuideV1.Y2 = ch;
        GuideV2.X1 = GuideV2.X2 = cw * 2.0 / 3.0; GuideV2.Y1 = 0; GuideV2.Y2 = ch;
        GuideH1.Y1 = GuideH1.Y2 = ch / 3.0; GuideH1.X1 = 0; GuideH1.X2 = cw;
        GuideH2.Y1 = GuideH2.Y2 = ch * 2.0 / 3.0; GuideH2.X1 = 0; GuideH2.X2 = cw;

        double safeW = cw * 0.90;
        double safeH = ch * 0.90;
        GuideSafeRect.Width = safeW;
        GuideSafeRect.Height = safeH;
        Canvas.SetLeft(GuideSafeRect, (cw - safeW) * 0.5);
        Canvas.SetTop(GuideSafeRect, (ch - safeH) * 0.5);

        double cx = cw * 0.5, cy = ch * 0.5;
        GuideCrossH.X1 = cx - 10; GuideCrossH.X2 = cx + 10; GuideCrossH.Y1 = GuideCrossH.Y2 = cy;
        GuideCrossV.Y1 = cy - 10; GuideCrossV.Y2 = cy + 10; GuideCrossV.X1 = GuideCrossV.X2 = cx;
    }

    private void CanvasFrame_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        bool hasClip = _selectedClip != null;
        var menu = new ContextMenu { PlacementTarget = CanvasFrame };

        void Add(string header, string actionTag, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            mi.Click += (_, _) => PreviewContextActionRequested?.Invoke(actionTag);
            menu.Items.Add(mi);
        }

        Add("⌖ 位置一键居中（含裁剪视觉居中）", "center", hasClip);
        Add("⛶ 完整显示 (保比例)", "fit_contain", hasClip);
        Add("⬛ 等比铺满 (裁边)", "fit_cover", hasClip);
        menu.Items.Add(new Separator());
        Add("⇄ 水平镜像", "flip_h", hasClip);
        Add("⇅ 垂直翻转", "flip_v", hasClip);
        Add("✂ 清除四边裁剪", "clear_crop", hasClip);
        menu.Items.Add(new Separator());
        Add("📷 定格当前帧 (Shift+F)", "freeze", true);
        Add("↺ 重置画面变换", "reset", hasClip);

        menu.IsOpen = true;
        e.Handled = true;
    }

    public static (double posXPct, double posYPct) ComputeCenteredPositionPercent(
        TimelineClip clip,
        MediaAsset asset,
        double canvasW,
        double canvasH)
    {
        double cL = Math.Clamp(clip.CropLeftPercent, 0, 49) / 100.0;
        double cR = Math.Clamp(clip.CropRightPercent, 0, 49) / 100.0;
        double cT = Math.Clamp(clip.CropTopPercent, 0, 49) / 100.0;
        double cB = Math.Clamp(clip.CropBottomPercent, 0, 49) / 100.0;
        if (Math.Abs(cL - cR) < 0.0005 && Math.Abs(cT - cB) < 0.0005)
            return (0.0, 0.0);

        int srcW = Math.Max(2, asset.PrimaryVideo?.Width ?? (int)canvasW);
        int srcH = Math.Max(2, asset.PrimaryVideo?.Height ?? (int)canvasH);
        double fitScale = clip.FitCover
            ? Math.Max(canvasW / srcW, canvasH / srcH)
            : Math.Min(canvasW / srcW, canvasH / srcH);
        double baseW = srcW * fitScale;
        double baseH = srcH * fitScale;

        double sx = Math.Clamp(clip.ScaleXPercent / 100.0, 0.05, 5.0);
        double sy = Math.Clamp(clip.ScaleYPercent / 100.0, 0.05, 5.0);
        double flipX = clip.FlipHorizontal ? -1.0 : 1.0;
        double flipY = clip.FlipVertical ? -1.0 : 1.0;

        double localOffX = (cL - cR) * 0.5 * baseW * sx * flipX;
        double localOffY = (cT - cB) * 0.5 * baseH * sy * flipY;
        double rad = clip.RotationDegrees * Math.PI / 180.0;
        double shiftX = localOffX * Math.Cos(rad) - localOffY * Math.Sin(rad);
        double shiftY = localOffX * Math.Sin(rad) + localOffY * Math.Cos(rad);

        double px = Math.Clamp((-shiftX / Math.Max(1.0, canvasW)) * 100.0, -100, 100);
        double py = Math.Clamp((-shiftY / Math.Max(1.0, canvasH)) * 100.0, -100, 100);
        return (Math.Round(px, 1), Math.Round(py, 1));
    }

    private void Pasteboard_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        PreviewWheelZoomRequested?.Invoke(e.Delta, shift);
        e.Handled = true;
    }

    public void SetHardwareDecoding(bool useGpu)
    {
        _useGpuDecode = useGpu;
        foreach (var p in _playersByTrackId.Values)
            p.SetHardwareDecoding(useGpu);
    }

    public void SetSelectedClip(TimelineClip? clip, MediaAsset? asset)
    {
        _selectedClip = clip;
        _selectedAsset = asset;
        UpdateSelectionOverlay();
    }

    public void SetMute(bool muted)
    {
        foreach (var ap in _audioPlayersByTrackId.Values)
            ap.SetMute(muted);
    }

    public MpvLayerPlayer? GetPrimaryPlayer()
    {
        if (!string.IsNullOrEmpty(_primaryVideoTrackId) && _playersByTrackId.TryGetValue(_primaryVideoTrackId, out var p))
            return p;
        return _playersByTrackId.Values.FirstOrDefault(x => x.IsReady);
    }

    public string GetActiveHwdec()
    {
        var p = GetPrimaryPlayer();
        if (p == null) return _useGpuDecode ? "GPU 待机" : "CPU 待机";
        var dec = p.GetActiveHwdec();
        int count = _playersByTrackId.Values.Count(x => !string.IsNullOrEmpty(x.CurrentFilePath));
        return count > 1 ? $"{dec} · {count}层" : dec;
    }

    public double GetVideoFps() => GetPrimaryPlayer()?.GetVideoFps() ?? 0;

    public double GetPrimaryTimePos()
    {
        if (!string.IsNullOrEmpty(_primaryAudioTrackId) && _audioPlayersByTrackId.TryGetValue(_primaryAudioTrackId, out var ap) && !string.IsNullOrEmpty(ap.CurrentFilePath))
            return ap.GetTimePos();
        return GetPrimaryPlayer()?.GetTimePos() ?? 0;
    }

    public void FrameStepAll()
    {
        foreach (var p in _playersByTrackId.Values)
            if (!string.IsNullOrEmpty(p.CurrentFilePath)) p.FrameStep();
    }

    public void FrameBackStepAll()
    {
        foreach (var p in _playersByTrackId.Values)
            if (!string.IsNullOrEmpty(p.CurrentFilePath)) p.FrameBackStep();
    }

    public void SetPlayDirectionAll(bool backward)
    {
        foreach (var p in _playersByTrackId.Values)
            p.SetPlayDirection(backward);
        foreach (var ap in _audioPlayersByTrackId.Values)
            ap.SetPlayDirection(backward);
    }

    public void SetPausedAll(bool paused)
    {
        foreach (var p in _playersByTrackId.Values)
            p.SetPaused(paused);
        foreach (var ap in _audioPlayersByTrackId.Values)
            ap.SetPaused(paused);
    }

    public void StopAll()
    {
        foreach (var p in _playersByTrackId.Values)
            p.Stop();
        foreach (var ap in _audioPlayersByTrackId.Values)
            ap.Stop();
        LayerHost.Children.Clear();
        _layerImagesByTrackId.Clear();
        _layerVisualCache.Clear();
        _lastLayerStates.Clear();
        _primaryVideoTrackId = string.Empty;
        _primaryAudioTrackId = string.Empty;
        UpdateSelectionOverlay();
    }

    public void Cleanup()
    {
        foreach (var p in _playersByTrackId.Values)
            p.Dispose();
        _playersByTrackId.Clear();
        foreach (var ap in _audioPlayersByTrackId.Values)
            ap.Dispose();
        _audioPlayersByTrackId.Clear();
        _layerImagesByTrackId.Clear();
        _layerVisualCache.Clear();
        _lastLayerStates.Clear();
        _rawImageCache.Clear();
        _blendedImageCache.Clear();
        LayerHost.Children.Clear();
    }

    /// <summary>
    /// Synchronizes stacked bottom-to-top active video/image layers WITHOUT blocking UI thread.
    /// </summary>
    public void SyncLayers(
        IReadOnlyList<ActivePreviewLayer> activeLayers,
        double playheadSeconds,
        bool isPlaying,
        double playbackSpeed,
        bool backward,
        bool forceSeek,
        bool exactSeek = true)
    {
        double cw = Math.Max(10, CanvasFrame.Width);
        double ch = Math.Max(10, CanvasFrame.Height);

        var activeTrackIds = new HashSet<string>();
        _primaryVideoTrackId = string.Empty;
        int activeVideoCount = 0;

        for (int i = activeLayers.Count - 1; i >= 0; i--)
        {
            if (!activeLayers[i].Asset.IsImage)
            {
                activeVideoCount++;
                if (string.IsNullOrEmpty(_primaryVideoTrackId))
                    _primaryVideoTrackId = activeLayers[i].Track.Id;
            }
        }

        var (budgetW, budgetH) = ComputeRenderBudget(activeVideoCount);

        int layerZ = 0;
        for (int i = 0; i < activeLayers.Count; i++)
        {
            var layer = activeLayers[i];
            string trId = layer.Track.Id;
            activeTrackIds.Add(trId);

            if (!_layerImagesByTrackId.TryGetValue(trId, out var img))
            {
                img = new Image
                {
                    Stretch = Stretch.Uniform, // CRITICAL: never distort native aspect ratio!
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    IsHitTestVisible = false
                };
                _layerImagesByTrackId[trId] = img;
            }
            RenderOptions.SetBitmapScalingMode(img, isPlaying ? BitmapScalingMode.LowQuality : BitmapScalingMode.Linear);

            if (!LayerHost.Children.Contains(img))
                LayerHost.Children.Add(img);
            Panel.SetZIndex(img, layerZ++);

            if (layer.Asset.IsImage)
            {
                var src = GetOrLoadImageSource(layer.Asset, layer.Clip.BlendMode);
                if (img.Source != src) img.Source = src;
            }
            else
            {
                var player = GetOrCreateVideoPlayer(trId);
                if (player != null)
                {
                    int srcW = Math.Max(0, layer.Asset.PrimaryVideo?.Width ?? 0);
                    int srcH = Math.Max(0, layer.Asset.PrimaryVideo?.Height ?? 0);
                    double targetSrcTime = layer.Clip.TimelineToSourceTime(playheadSeconds);
                    bool needLoad = !string.Equals(player.CurrentFilePath, layer.Asset.FilePath, StringComparison.OrdinalIgnoreCase);

                    string desiredVid = layer.Asset.VideoStreams.Count() > 1
                        ? (layer.Clip.SourceTypeRelativeIndex + 1).ToString(CultureInfo.InvariantCulture)
                        : "auto";

                    if (needLoad)
                    {
                        img.Source = null; // Clear previous clip frame immediately to prevent stretched flash!
                        player.LoadFile(layer.Asset.FilePath, targetSrcTime, startPaused: !isPlaying, srcW, srcH);
                        player.SetVideoTrack(desiredVid);
                    }
                    else
                    {
                        player.SetVideoTrack(desiredVid);
                        if (forceSeek)
                        {
                            player.Seek(targetSrcTime, exact: exactSeek);
                        }
                        else if (isPlaying)
                        {
                            double mpvPos = player.GetTimePos();
                            if (Math.Abs(mpvPos - targetSrcTime) > (trId == _primaryVideoTrackId ? 0.16 : 0.12))
                                player.Seek(targetSrcTime, exact: false);
                        }
                    }

                    bool effectiveBackward = backward ^ layer.Clip.IsReversed;
                    player.SetPlayDirection(effectiveBackward);
                    player.SetSpeed(playbackSpeed * layer.Clip.SpeedFactor);
                    player.SetPaused(!isPlaying);
                    int layerBudgetW = budgetW, layerBudgetH = budgetH;
                    if (layer.Clip.FitCover && srcW > 0 && srcH > 0)
                    {
                        double coverScale = Math.Max((double)budgetW / srcW, (double)budgetH / srcH);
                        layerBudgetW = Math.Clamp(((int)Math.Ceiling(srcW * coverScale) / 4) * 4, budgetW, 1920);
                        layerBudgetH = Math.Clamp(((int)Math.Ceiling(srcH * coverScale) / 4) * 4, budgetH, 1920);
                    }
                    player.RequestRender(layerBudgetW, layerBudgetH, srcW, srcH, layer.Clip.BlendMode, forceRender: forceSeek);
                }
            }

            _lastLayerStates[trId] = (layer.Clip, layer.Asset, layer.EffectiveOpacityPercent);
            ApplyLayerVisualTransform(trId, img, layer.Clip, layer.Asset, cw, ch, layer.EffectiveOpacityPercent);
        }

        foreach (var kv in _layerImagesByTrackId.ToList())
        {
            if (!activeTrackIds.Contains(kv.Key))
            {
                LayerHost.Children.Remove(kv.Value);
                _lastLayerStates.Remove(kv.Key);
                if (_playersByTrackId.TryGetValue(kv.Key, out var idlePlayer))
                    idlePlayer.SetPaused(true);
            }
        }

        UpdateSelectionOverlay();
    }

    /// <summary>
    /// Synchronizes independent audio-only libmpv players for true multi-track WASAPI mixing
    /// (e.g., multi-track game/voice audio + BGM) with full -60..+24 dB real-time volume.
    /// </summary>
    public void SyncAudioLayers(
        IReadOnlyList<ActiveAudioLayer> audioLayers,
        double playheadSeconds,
        bool isPlaying,
        double playbackSpeed,
        bool backward,
        double masterVolume0To100,
        bool isMuted,
        bool forceSeek,
        bool exactSeek = true)
    {
        var activeIds = new HashSet<string>();
        _primaryAudioTrackId = string.Empty;

        for (int i = 0; i < audioLayers.Count; i++)
        {
            var layer = audioLayers[i];
            string trId = layer.Track.Id;
            activeIds.Add(trId);
            if (string.IsNullOrEmpty(_primaryAudioTrackId))
                _primaryAudioTrackId = trId;

            var ap = GetOrCreateAudioPlayer(trId);
            if (ap == null) continue;

            double targetSrcTime = layer.Clip.TimelineToSourceTime(playheadSeconds);
            string desiredAid = layer.Asset.AudioStreams.Count() > 1
                ? (layer.Clip.SourceTypeRelativeIndex + 1).ToString(CultureInfo.InvariantCulture)
                : "auto";
            bool needLoad = !string.Equals(ap.CurrentFilePath, layer.Asset.FilePath, StringComparison.OrdinalIgnoreCase);

            if (needLoad)
            {
                ap.LoadFile(layer.Asset.FilePath, desiredAid, targetSrcTime, startPaused: !isPlaying);
            }
            else
            {
                ap.SetAudioTrack(desiredAid);
                if (forceSeek)
                {
                    ap.Seek(targetSrcTime, exact: exactSeek);
                }
                else if (isPlaying)
                {
                    double pos = ap.GetTimePos();
                    if (Math.Abs(pos - targetSrcTime) > 0.14)
                        ap.Seek(targetSrcTime, exact: false);
                }
            }

            ap.SetMute(isMuted);
            ap.SetVolumeGain(layer.EffectiveGainDb, layer.FadeFactor01, masterVolume0To100);
            ap.SetPlayDirection(backward ^ layer.Clip.IsReversed);
            ap.SetSpeed(playbackSpeed * layer.Clip.SpeedFactor);
            ap.SetPaused(!isPlaying);
        }

        foreach (var kv in _audioPlayersByTrackId)
        {
            if (!activeIds.Contains(kv.Key))
                kv.Value.SetPaused(true);
        }
    }

    /// <summary>
    /// Zero-blocking UI-thread presentation of finished background frames (~0.2ms memcpy).
    /// </summary>
    public void PresentReadyFrames(IReadOnlyList<ActivePreviewLayer> activeLayers)
    {
        for (int i = 0; i < activeLayers.Count; i++)
        {
            var layer = activeLayers[i];
            if (layer.Asset.IsImage) continue;
            if (_playersByTrackId.TryGetValue(layer.Track.Id, out var player))
            {
                if (player.PresentLatestFrameIfReady() && _layerImagesByTrackId.TryGetValue(layer.Track.Id, out var img))
                {
                    if (player.FrameBitmap != null && !ReferenceEquals(img.Source, player.FrameBitmap))
                        img.Source = player.FrameBitmap;
                }
            }
        }
    }

    private MpvLayerPlayer? GetOrCreateVideoPlayer(string trackId)
    {
        if (_playersByTrackId.TryGetValue(trackId, out var existing))
            return existing;

        if (_playersByTrackId.Count >= MaxSimultaneousVideoPlayers)
        {
            var oldest = _playersByTrackId.First();
            oldest.Value.Dispose();
            _playersByTrackId.Remove(oldest.Key);
        }

        var player = new MpvLayerPlayer();
        if (player.Initialize(_useGpuDecode))
        {
            _playersByTrackId[trackId] = player;
            return player;
        }
        return null;
    }

    private MpvAudioPlayer? GetOrCreateAudioPlayer(string trackId)
    {
        if (_audioPlayersByTrackId.TryGetValue(trackId, out var existing))
            return existing;

        if (_audioPlayersByTrackId.Count >= MaxSimultaneousAudioPlayers)
        {
            var oldest = _audioPlayersByTrackId.First();
            oldest.Value.Dispose();
            _audioPlayersByTrackId.Remove(oldest.Key);
        }

        var ap = new MpvAudioPlayer();
        if (ap.Initialize())
        {
            _audioPlayersByTrackId[trackId] = ap;
            return ap;
        }
        return null;
    }

    private BitmapSource? GetOrLoadImageSource(MediaAsset asset, ClipBlendMode mode)
    {
        if (!_rawImageCache.TryGetValue(asset.Id, out var raw))
        {
            try
            {
                var bytes = File.ReadAllBytes(asset.FilePath);
                using var ms = new MemoryStream(bytes);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                raw = bmp;
                _rawImageCache[asset.Id] = raw;
            }
            catch
            {
                return asset.CoverThumbnail;
            }
        }

        if (mode == ClipBlendMode.Normal) return raw;
        var key = (asset.Id, mode);
        if (_blendedImageCache.TryGetValue(key, out var blended)) return blended;
        blended = MpvLayerPlayer.CreateBlendedImageCopy(raw, mode);
        _blendedImageCache[key] = blended;
        return blended;
    }

    private static (double baseW, double baseH, double cropX, double cropY, double cropW, double cropH, double effW, double effH, double centerX, double centerY) ComputeLayerGeometry(
        TimelineClip clip,
        MediaAsset asset,
        double canvasW,
        double canvasH)
    {
        int srcW = Math.Max(2, asset.PrimaryVideo?.Width ?? (int)canvasW);
        int srcH = Math.Max(2, asset.PrimaryVideo?.Height ?? (int)canvasH);

        double fitScale = clip.FitCover
            ? Math.Max(canvasW / srcW, canvasH / srcH)
            : Math.Min(canvasW / srcW, canvasH / srcH);
        double baseW = srcW * fitScale;
        double baseH = srcH * fitScale;

        double cL = Math.Clamp(clip.CropLeftPercent, 0, 49) / 100.0;
        double cR = Math.Clamp(clip.CropRightPercent, 0, 49) / 100.0;
        double cT = Math.Clamp(clip.CropTopPercent, 0, 49) / 100.0;
        double cB = Math.Clamp(clip.CropBottomPercent, 0, 49) / 100.0;

        double cropX = baseW * cL;
        double cropY = baseH * cT;
        double cropW = Math.Max(2, baseW * Math.Max(0.02, 1.0 - cL - cR));
        double cropH = Math.Max(2, baseH * Math.Max(0.02, 1.0 - cT - cB));

        double sx = Math.Clamp(clip.ScaleXPercent / 100.0, 0.05, 5.0);
        double sy = Math.Clamp(clip.ScaleYPercent / 100.0, 0.05, 5.0);
        double flipX = clip.FlipHorizontal ? -1.0 : 1.0;
        double flipY = clip.FlipVertical ? -1.0 : 1.0;

        // Exact offset of the cropped visible center relative to the uncropped image center
        double localOffsetX = (cL - cR) * 0.5 * baseW * sx * flipX;
        double localOffsetY = (cT - cB) * 0.5 * baseH * sy * flipY;

        double rad = clip.RotationDegrees * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);

        double baseCx = canvasW * 0.5 + (clip.PositionXPercent / 100.0) * canvasW;
        double baseCy = canvasH * 0.5 + (clip.PositionYPercent / 100.0) * canvasH;
        double cx = baseCx + (localOffsetX * cos - localOffsetY * sin);
        double cy = baseCy + (localOffsetX * sin + localOffsetY * cos);

        return (baseW, baseH, cropX, cropY, cropW, cropH, cropW * sx, cropH * sy, cx, cy);
    }

    private void ApplyLayerVisualTransform(
        string trackId,
        Image img,
        TimelineClip clip,
        MediaAsset asset,
        double canvasW,
        double canvasH,
        double effectiveOpacityPct)
    {
        if (!_layerVisualCache.TryGetValue(trackId, out var cache))
        {
            cache = new LayerVisualCache();
            _layerVisualCache[trackId] = cache;
            img.RenderTransform = cache.Group;
        }
        else if (!ReferenceEquals(img.RenderTransform, cache.Group))
        {
            img.RenderTransform = cache.Group;
        }

        var (baseW, baseH, cropX, cropY, cropW, cropH, _, _, _, _) = ComputeLayerGeometry(clip, asset, canvasW, canvasH);
        if (double.IsNaN(img.Width) || Math.Abs(img.Width - baseW) > 0.1) img.Width = baseW;
        if (double.IsNaN(img.Height) || Math.Abs(img.Height - baseH) > 0.1) img.Height = baseH;
        // Canvas positioning allows FitCover layers to exceed canvasW/canvasH and clip cleanly!
        Canvas.SetLeft(img, (canvasW - baseW) * 0.5);
        Canvas.SetTop(img, (canvasH - baseH) * 0.5);
        double targetOp = Math.Clamp(effectiveOpacityPct / 100.0, 0, 1);
        if (Math.Abs(img.Opacity - targetOp) > 0.002) img.Opacity = targetOp;

        bool hasCrop = clip.CropLeftPercent > 0.05 || clip.CropRightPercent > 0.05 ||
                       clip.CropTopPercent > 0.05 || clip.CropBottomPercent > 0.05;
        if (hasCrop)
        {
            cache.ClipGeo.Rect = new Rect(cropX, cropY, cropW, cropH);
            if (!ReferenceEquals(img.Clip, cache.ClipGeo))
                img.Clip = cache.ClipGeo;
        }
        else if (img.Clip != null)
        {
            img.Clip = null;
        }

        cache.Scale.ScaleX = Math.Clamp(clip.ScaleXPercent / 100.0, 0.05, 5.0) * (clip.FlipHorizontal ? -1.0 : 1.0);
        cache.Scale.ScaleY = Math.Clamp(clip.ScaleYPercent / 100.0, 0.05, 5.0) * (clip.FlipVertical ? -1.0 : 1.0);
        cache.Rotate.Angle = clip.RotationDegrees;
        cache.Translate.X = (clip.PositionXPercent / 100.0) * canvasW;
        cache.Translate.Y = (clip.PositionYPercent / 100.0) * canvasH;
    }

    #region Selection Bounding Box (Exact Cropped Center) + 4 Corner Scale Handles + 4 Edge Crop Handles
    public void UpdateSelectionOverlay()
    {
        double cw = CanvasFrame.Width;
        double ch = CanvasFrame.Height;
        if (!_showMediaBorder || _selectedClip == null || _selectedAsset?.PrimaryVideo == null || cw <= 10 || ch <= 10)
        {
            SelectionBox.Visibility = Visibility.Collapsed;
            HandleTL.Visibility = HandleTR.Visibility = HandleBL.Visibility = HandleBR.Visibility = Visibility.Collapsed;
            HandleCropT.Visibility = HandleCropB.Visibility = HandleCropL.Visibility = HandleCropR.Visibility = Visibility.Collapsed;
            RotateStem.Visibility = RotateHandle.Visibility = RotateAngleBadge.Visibility = Visibility.Collapsed;
            CenterGuideV.Visibility = CenterGuideH.Visibility = Visibility.Collapsed;
            return;
        }

        var (_, _, _, _, _, _, effW, effH, cx, cy) = ComputeLayerGeometry(_selectedClip, _selectedAsset, cw, ch);
        double boxW = Math.Max(12, effW);
        double boxH = Math.Max(12, effH);
        double hw = boxW * 0.5;
        double hh = boxH * 0.5;

        double deg = _selectedClip.RotationDegrees;
        double rad = deg * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);

        SelectionBox.Visibility = Visibility.Visible;
        SelectionBox.Width = boxW;
        SelectionBox.Height = boxH;
        Canvas.SetLeft(SelectionBox, cx - hw);
        Canvas.SetTop(SelectionBox, cy - hh);
        _selectionBoxRotate.Angle = deg;
        _cropHandleRotate.Angle = deg;

        // 4 corner scale handles (16x16 enlarged hit area)
        PositionHandle(HandleTL, cx + (-hw * cos - -hh * sin), cy + (-hw * sin + -hh * cos), 8, 8);
        PositionHandle(HandleTR, cx + (hw * cos - -hh * sin), cy + (hw * sin + -hh * cos), 8, 8);
        PositionHandle(HandleBL, cx + (-hw * cos - hh * sin), cy + (-hw * sin + hh * cos), 8, 8);
        PositionHandle(HandleBR, cx + (hw * cos - hh * sin), cy + (hw * sin + hh * cos), 8, 8);

        // 4 mid-edge stretch/crop handles (enlarged hit area)
        double topX = cx + hh * sin;
        double topY = cy - hh * cos;
        PositionHandle(HandleCropT, topX, topY, 17, 8);
        PositionHandle(HandleCropB, cx - hh * sin, cy + hh * cos, 17, 8);
        PositionHandle(HandleCropL, cx - hw * cos, cy - hw * sin, 8, 17);
        PositionHandle(HandleCropR, cx + hw * cos, cy + hw * sin, 8, 17);

        // Rotation handle along outward normal from top-center (flips inward & clamps if near edge!)
        double nx = sin;
        double ny = -cos;
        double anchorX = Math.Clamp(topX, 4, cw - 4);
        double anchorY = Math.Clamp(topY, 4, ch - 4);
        double rx = anchorX + 28 * nx;
        double ry = anchorY + 28 * ny;
        if (rx < 14 || rx > cw - 14 || ry < 14 || ry > ch - 14)
        {
            rx = anchorX - 30 * nx;
            ry = anchorY - 30 * ny;
        }
        rx = Math.Clamp(rx, 14, cw - 14);
        ry = Math.Clamp(ry, 14, ch - 14);

        RotateStem.Visibility = Visibility.Visible;
        RotateStem.X1 = anchorX;
        RotateStem.Y1 = anchorY;
        RotateStem.X2 = rx;
        RotateStem.Y2 = ry;
        PositionHandle(RotateHandle, rx, ry, 11, 11);

        if (_isDraggingRotate)
        {
            RotateAngleBadge.Visibility = Visibility.Visible;
            Canvas.SetLeft(RotateAngleBadge, Math.Clamp(rx + 16, 4, Math.Max(4, cw - 96)));
            Canvas.SetTop(RotateAngleBadge, Math.Clamp(ry - 12, 4, Math.Max(4, ch - 28)));
        }
        else
        {
            RotateAngleBadge.Visibility = Visibility.Collapsed;
        }

        CenterGuideV.Visibility = _showCenterXGuide ? Visibility.Visible : Visibility.Collapsed;
        CenterGuideV.X1 = CenterGuideV.X2 = cw * 0.5;
        CenterGuideV.Y1 = 0; CenterGuideV.Y2 = ch;

        CenterGuideH.Visibility = _showCenterYGuide ? Visibility.Visible : Visibility.Collapsed;
        CenterGuideH.Y1 = CenterGuideH.Y2 = ch * 0.5;
        CenterGuideH.X1 = 0; CenterGuideH.X2 = cw;
    }

    private static void PositionHandle(FrameworkElement handle, double cx, double cy, double halfW, double halfH)
    {
        handle.Visibility = Visibility.Visible;
        Canvas.SetLeft(handle, cx - halfW);
        Canvas.SetTop(handle, cy - halfH);
    }

    private void SelectionBox_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_selectedClip == null) return;
        _isDraggingMove = true;
        _dragStartPt = e.GetPosition(OverlayCanvas);
        _dragOriginPosX = _selectedClip.PositionXPercent;
        _dragOriginPosY = _selectedClip.PositionYPercent;
        TransformEditStarted?.Invoke();
        SelectionBox.CaptureMouse();
        e.Handled = true;
    }

    private void SelectionBox_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingMove || _selectedClip == null) return;
        var pt = e.GetPosition(OverlayCanvas);
        double cw = Math.Max(10, CanvasFrame.Width);
        double ch = Math.Max(10, CanvasFrame.Height);

        double nextX = Math.Clamp(_dragOriginPosX + ((pt.X - _dragStartPt.X) / cw) * 100.0, -100, 100);
        double nextY = Math.Clamp(_dragOriginPosY + ((pt.Y - _dragStartPt.Y) / ch) * 100.0, -100, 100);

        _showCenterXGuide = Math.Abs(nextX) <= 1.5;
        _showCenterYGuide = Math.Abs(nextY) <= 1.5;
        if (_showCenterXGuide) nextX = 0;
        if (_showCenterYGuide) nextY = 0;

        _selectedClip.PositionXPercent = Math.Round(nextX, 1);
        _selectedClip.PositionYPercent = Math.Round(nextY, 1);
        UpdateSelectionOverlay();
        ClipTransformChanged?.Invoke(_selectedClip);
    }

    private void SelectionBox_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingMove) return;
        _isDraggingMove = false;
        _showCenterXGuide = _showCenterYGuide = false;
        SelectionBox.ReleaseMouseCapture();
        UpdateSelectionOverlay();
    }

    private void Handle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_selectedClip == null || sender is not FrameworkElement el) return;
        _isDraggingHandle = true;
        _dragStartPt = e.GetPosition(OverlayCanvas);
        _dragOriginScaleX = _selectedClip.ScaleXPercent;
        _dragOriginScaleY = _selectedClip.ScaleYPercent;
        TransformEditStarted?.Invoke();
        el.CaptureMouse();
        e.Handled = true;
    }

    private void Handle_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingHandle || _selectedClip == null || _selectedAsset == null) return;
        var pt = e.GetPosition(OverlayCanvas);
        double cw = Math.Max(10, CanvasFrame.Width);
        double ch = Math.Max(10, CanvasFrame.Height);

        var (_, _, _, _, _, _, _, _, cx, cy) = ComputeLayerGeometry(_selectedClip, _selectedAsset, cw, ch);

        double rad = -_selectedClip.RotationDegrees * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);

        double sdx0 = _dragStartPt.X - cx;
        double sdy0 = _dragStartPt.Y - cy;
        double cdx0 = pt.X - cx;
        double cdy0 = pt.Y - cy;

        double startDx = Math.Max(8, Math.Abs(sdx0 * cos - sdy0 * sin));
        double startDy = Math.Max(8, Math.Abs(sdx0 * sin + sdy0 * cos));
        double curDx = Math.Max(4, Math.Abs(cdx0 * cos - cdy0 * sin));
        double curDy = Math.Max(4, Math.Abs(cdx0 * sin + cdy0 * cos));

        double factorX = curDx / startDx;
        double factorY = curDy / startDy;

        if (_selectedClip.LockAspectScale)
        {
            double uniform = Math.Max(0.05, (factorX + factorY) * 0.5);
            double next = Math.Round(Math.Clamp(_dragOriginScaleX * uniform, 10, 300), 1);
            _selectedClip.ScaleXPercent = next;
            _selectedClip.ScaleYPercent = next;
        }
        else
        {
            _selectedClip.ScaleXPercent = Math.Round(Math.Clamp(_dragOriginScaleX * factorX, 10, 300), 1);
            _selectedClip.ScaleYPercent = Math.Round(Math.Clamp(_dragOriginScaleY * factorY, 10, 300), 1);
        }

        UpdateSelectionOverlay();
        ClipTransformChanged?.Invoke(_selectedClip);
    }

    private void Handle_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingHandle) return;
        _isDraggingHandle = false;
        (sender as FrameworkElement)?.ReleaseMouseCapture();
        UpdateSelectionOverlay();
    }

    private void CropHandle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_selectedClip == null || sender is not FrameworkElement el) return;
        _isDraggingCrop = true;
        _edgeDragIsCrop = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        _activeCropEdge = el.Tag?.ToString() ?? "T";
        _dragStartPt = e.GetPosition(OverlayCanvas);
        _dragOriginScaleX = _selectedClip.ScaleXPercent;
        _dragOriginScaleY = _selectedClip.ScaleYPercent;
        _dragOriginCropT = _selectedClip.CropTopPercent;
        _dragOriginCropB = _selectedClip.CropBottomPercent;
        _dragOriginCropL = _selectedClip.CropLeftPercent;
        _dragOriginCropR = _selectedClip.CropRightPercent;
        TransformEditStarted?.Invoke();
        el.CaptureMouse();
        e.Handled = true;
    }

    private void CropHandle_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingCrop || _selectedClip == null || _selectedAsset == null) return;
        var pt = e.GetPosition(OverlayCanvas);
        double cw = Math.Max(10, CanvasFrame.Width);
        double ch = Math.Max(10, CanvasFrame.Height);
        var (baseW, baseH, _, _, _, _, _, _, cx, cy) = ComputeLayerGeometry(_selectedClip, _selectedAsset, cw, ch);

        double rad = -_selectedClip.RotationDegrees * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);

        if (!_edgeDragIsCrop)
        {
            // Default: drag mid-edge handles to independently stretch Width/Height (auto-unlocks aspect lock!)
            _selectedClip.LockAspectScale = false;
            double sdx0 = _dragStartPt.X - cx;
            double sdy0 = _dragStartPt.Y - cy;
            double cdx0 = pt.X - cx;
            double cdy0 = pt.Y - cy;

            double startLocalX = sdx0 * cos - sdy0 * sin;
            double startLocalY = sdx0 * sin + sdy0 * cos;
            double curLocalX = cdx0 * cos - cdy0 * sin;
            double curLocalY = cdx0 * sin + cdy0 * cos;

            if (_activeCropEdge is "L" or "R")
            {
                double factorX = Math.Max(4, Math.Abs(curLocalX)) / Math.Max(8, Math.Abs(startLocalX));
                _selectedClip.ScaleXPercent = Math.Round(Math.Clamp(_dragOriginScaleX * factorX, 10, 300), 1);
            }
            else
            {
                double factorY = Math.Max(4, Math.Abs(curLocalY)) / Math.Max(8, Math.Abs(startLocalY));
                _selectedClip.ScaleYPercent = Math.Round(Math.Clamp(_dragOriginScaleY * factorY, 10, 300), 1);
            }

            UpdateSelectionOverlay();
            ClipTransformChanged?.Invoke(_selectedClip);
            return;
        }

        // Alt + Drag: edge crop
        double sx = Math.Max(0.05, _selectedClip.ScaleXPercent / 100.0);
        double sy = Math.Max(0.05, _selectedClip.ScaleYPercent / 100.0);
        double flipX = _selectedClip.FlipHorizontal ? -1.0 : 1.0;
        double flipY = _selectedClip.FlipVertical ? -1.0 : 1.0;

        double rawDx = pt.X - _dragStartPt.X;
        double rawDy = pt.Y - _dragStartPt.Y;
        double localDx = (rawDx * cos - rawDy * sin) * flipX;
        double localDy = (rawDx * sin + rawDy * cos) * flipY;

        double pctDx = (localDx / Math.Max(10, baseW * sx)) * 100.0;
        double pctDy = (localDy / Math.Max(10, baseH * sy)) * 100.0;

        switch (_activeCropEdge)
        {
            case "L":
                _selectedClip.CropLeftPercent = Math.Round(Math.Clamp(_dragOriginCropL + pctDx, 0, Math.Min(49, 98 - _selectedClip.CropRightPercent)), 1);
                break;
            case "R":
                _selectedClip.CropRightPercent = Math.Round(Math.Clamp(_dragOriginCropR - pctDx, 0, Math.Min(49, 98 - _selectedClip.CropLeftPercent)), 1);
                break;
            case "T":
                _selectedClip.CropTopPercent = Math.Round(Math.Clamp(_dragOriginCropT + pctDy, 0, Math.Min(49, 98 - _selectedClip.CropBottomPercent)), 1);
                break;
            case "B":
                _selectedClip.CropBottomPercent = Math.Round(Math.Clamp(_dragOriginCropB - pctDy, 0, Math.Min(49, 98 - _selectedClip.CropTopPercent)), 1);
                break;
        }

        UpdateSelectionOverlay();
        ClipTransformChanged?.Invoke(_selectedClip);
    }

    private void CropHandle_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingCrop) return;
        _isDraggingCrop = false;
        _edgeDragIsCrop = false;
        (sender as FrameworkElement)?.ReleaseMouseCapture();
        UpdateSelectionOverlay();
    }

    private void RotateHandle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_selectedClip == null || _selectedAsset == null) return;
        double cw = Math.Max(10, CanvasFrame.Width);
        double ch = Math.Max(10, CanvasFrame.Height);
        var (_, _, _, _, _, _, _, _, cx, cy) = ComputeLayerGeometry(_selectedClip, _selectedAsset, cw, ch);
        var pt = e.GetPosition(OverlayCanvas);

        _isDraggingRotate = true;
        _dragStartAngleDeg = Math.Atan2(pt.Y - cy, pt.X - cx) * 180.0 / Math.PI;
        _dragOriginRotation = _selectedClip.RotationDegrees;
        RotateAngleText.Text = $"{_dragOriginRotation:0.0}°";
        TransformEditStarted?.Invoke();
        RotateHandle.CaptureMouse();
        UpdateSelectionOverlay();
        e.Handled = true;
    }

    private void RotateHandle_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingRotate || _selectedClip == null || _selectedAsset == null) return;
        double cw = Math.Max(10, CanvasFrame.Width);
        double ch = Math.Max(10, CanvasFrame.Height);
        var (_, _, _, _, _, _, _, _, cx, cy) = ComputeLayerGeometry(_selectedClip, _selectedAsset, cw, ch);
        var pt = e.GetPosition(OverlayCanvas);

        double curAngleDeg = Math.Atan2(pt.Y - cy, pt.X - cx) * 180.0 / Math.PI;
        double next = _dragOriginRotation + (curAngleDeg - _dragStartAngleDeg);
        // Normalize into (-180, 180]
        while (next > 180.0) next -= 360.0;
        while (next <= -180.0) next += 360.0;

        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (shift)
        {
            next = Math.Round(next / 15.0) * 15.0;
            if (next <= -180.0) next = 180.0;
            RotateAngleText.Text = $"{next:0.#}° · Shift吸附";
        }
        else
        {
            next = Math.Round(next, 1);
            RotateAngleText.Text = $"{next:0.0}°";
        }

        _selectedClip.RotationDegrees = next;
        UpdateSelectionOverlay();
        ClipTransformChanged?.Invoke(_selectedClip);
    }

    private void RotateHandle_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingRotate) return;
        _isDraggingRotate = false;
        RotateAngleBadge.Visibility = Visibility.Collapsed;
        RotateHandle.ReleaseMouseCapture();
        UpdateSelectionOverlay();
    }
    #endregion
}
